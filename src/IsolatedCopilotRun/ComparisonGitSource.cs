using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ComparisonCore;

namespace IsolatedCopilotRun;

internal static class ComparisonGitSource
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async Task<(string Commit, ComparisonSnapshot Snapshot)> ReadAsync(string repository, string revision,
        CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(repository) || revision.Length is < 7 or > 64 || !revision.All(Uri.IsHexDigit))
        {
            throw new ComparisonBlockedException("Supply an absolute local repository path and a commit ID.");
        }
        string root = Path.GetFullPath(repository);
        string gitDirectory = Path.Combine(root, ".git");
        if (root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed
            || !Directory.Exists(gitDirectory) || HasRedirectedDirectory(gitDirectory)
            || File.Exists(Path.Combine(gitDirectory, "objects", "info", "alternates")))
        {
            throw new ComparisonBlockedException("Use a local checkout with its own .git directory.");
        }
        string git = FindGit();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        try
        {
            var resolved = await QueryAsync(git, gitDirectory, 128, token, "rev-parse", "--verify", "--end-of-options", revision + "^{commit}");
            string commit = Encoding.ASCII.GetString(resolved).Trim();
            if (commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit)
                || !commit.StartsWith(revision, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Git did not resolve a full commit ID.");
            }
            var output = await QueryAsync(git, gitDirectory, 512 * 1024, token, "ls-tree", "-rz", "--full-tree", commit);
            if (output.Length == 0)
            {
                throw new InvalidDataException("The selected commit has no tracked files.");
            }
            string[] entries = StrictUtf8.GetString(output).Split('\0');
            if (entries.Length > ComparisonSnapshot.MaxFiles + 1 || entries[^1].Length != 0)
            {
                throw new InvalidDataException("The tracked file listing exceeds the project limit or is invalid.");
            }
            return (commit, await ReadFilesAsync(git, gitDirectory, entries, commit.Length, token));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ComparisonBlockedException("Reading the pinned Git snapshot timed out.");
        }
        catch (InvalidDataException exception)
        {
            throw new ComparisonBlockedException(exception.Message);
        }
        catch (DecoderFallbackException)
        {
            throw new ComparisonBlockedException("The selected commit contains a file name the snapshot reader cannot represent.");
        }
        catch (Exception exception) when (exception is IOException or Win32Exception)
        {
            throw new ComparisonBlockedException("Git could not read the selected commit and its local objects.");
        }
    }

    private static bool HasRedirectedDirectory(string path)
    {
        for (DirectoryInfo? dir = new(path); dir is not null; dir = dir.Parent)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static string FindGit()
    {
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (Path.IsPathFullyQualified(entry) && !entry.StartsWith(@"\\", StringComparison.Ordinal)
                && File.Exists(Path.Combine(entry, "git.exe")))
            {
                return Path.Combine(entry, "git.exe");
            }
        }
        throw new ComparisonBlockedException("Install Git for Windows and make git.exe available on PATH.");
    }

    internal static async Task<byte[]> DiffAsync(string scratch, int limit, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var process = Start(FindGit(), Path.Combine(scratch, ".git"), scratch,
                "diff", "--no-index", "--no-prefix", "--no-color", "--no-ext-diff", "--no-textconv",
                "--no-renames", "--text", "--unified=3", "--", "before", "after");
            return await ReadOutputAsync(process, limit, 1, "The Git diff exceeds the retained limit.", deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidDataException("Computing the retained Git diff timed out.");
        }
    }

    private static Process Start(string git, string gitDirectory, string directory, params string[] args)
    {
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        string[] options = ["--git-dir=" + gitDirectory, "--no-replace-objects",
            "-c", "protocol.allow=never", "-c", "core.fsmonitor=false"];
        foreach (string argument in options.Concat(args))
        {
            start.ArgumentList.Add(argument);
        }
        return Process.Start(start) ?? throw new IOException("Git did not start.");
    }

    private static async Task<byte[]> QueryAsync(string git, string gitDirectory, int limit, CancellationToken token,
        params string[] args)
    {
        using var process = Start(git, gitDirectory, Environment.SystemDirectory, args);
        return await ReadOutputAsync(process, limit, 0, "The Git metadata exceeds the snapshot limit.", token);
    }

    private static async Task<byte[]> ReadOutputAsync(Process process, int limit, int expectedExitCode,
        string limitMessage, CancellationToken token)
    {
        process.StandardInput.Close();
        var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            using var output = new MemoryStream();
            var stream = process.StandardOutput.BaseStream;
            byte[] buffer = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(buffer, token)) != 0)
            {
                if (output.Length + read > limit)
                {
                    throw new InvalidDataException(limitMessage);
                }
                output.Write(buffer, 0, read);
            }
            await CompleteAsync(process, error, token, expectedExitCode);
            return output.ToArray();
        }
        finally
        {
            Stop(process);
        }
    }

    private static async Task<ComparisonSnapshot> ReadFilesAsync(string git, string gitDirectory, string[] entries, int hashLength,
        CancellationToken token)
    {
        using var process = Start(git, gitDirectory, Environment.SystemDirectory, "cat-file", "--batch");
        var input = process.StandardInput;
        input.NewLine = "\n";
        var stream = process.StandardOutput.BaseStream;
        var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            var snapshot = new ComparisonSnapshot();
            var remaining = ComparisonSnapshot.MaxBytes;
            byte[] octet = new byte[1];
            byte[] header = new byte[128];
            for (int index = 0; index < entries.Length - 1; index++)
            {
                string entry = entries[index];
                int tab = entry.IndexOf('\t');
                if (tab < 0 || entry[..tab].Split(' ') is not [("100644" or "100755") and var mode, "blob", var hash]
                    || hash.Length != hashLength || !hash.All(Uri.IsHexDigit))
                {
                    throw new InvalidDataException("Only tracked regular Git files are supported (no symlinks or submodules).");
                }
                string path = entry[(tab + 1)..];
                if (!ComparisonSnapshot.SupportsPath(path))
                {
                    throw new InvalidDataException("The selected commit contains an unsupported project path.");
                }
                await input.WriteLineAsync(hash.AsMemory(), token);
                await input.FlushAsync(token);
                int length = 0;
                while (true)
                {
                    await stream.ReadExactlyAsync(octet, token);
                    if (octet[0] == '\n')
                    {
                        break;
                    }
                    if (length == header.Length)
                    {
                        throw new InvalidDataException("Invalid response from Git object storage.");
                    }
                    header[length++] = octet[0];
                }
                if (Encoding.ASCII.GetString(header, 0, length).Split(' ') is not [var seen, "blob", var size]
                    || seen != hash || !int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out int bytes)
                    || bytes > remaining)
                {
                    throw new InvalidDataException("A Git blob was unavailable or exceeded the snapshot size limit.");
                }
                byte[] content = new byte[bytes];
                await stream.ReadExactlyAsync(content, token);
                await stream.ReadExactlyAsync(octet, token);
                if (octet[0] != '\n')
                {
                    throw new InvalidDataException("Invalid Git blob delimiter.");
                }
                snapshot.Add(path, new(mode == "100755", content));
                remaining -= bytes;
            }
            input.Close();
            await CompleteAsync(process, error, token);
            return snapshot;
        }
        finally
        {
            Stop(process);
        }
    }

    private static async Task CompleteAsync(Process process, Task error, CancellationToken token, int expectedExitCode = 0)
    {
        await process.WaitForExitAsync(token);
        await error;
        if (process.ExitCode != expectedExitCode)
        {
            throw new IOException("Git did not complete the local snapshot operation.");
        }
    }

    private static void Stop(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
    }
}
