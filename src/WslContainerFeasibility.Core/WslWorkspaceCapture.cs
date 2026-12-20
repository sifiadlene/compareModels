using System.Diagnostics;
using System.Text;

namespace WslContainerFeasibility;

internal static class WslWorkspaceCapture
{
    internal const string PinnedCliVersion = "3.0.5.0";
    internal const int ArchiveLimit = 16 * 1024 * 1024;
    private const int DiagnosticLimit = 64 * 1024;
    private const int FileLimit = 8 * 1024 * 1024;
    private const int EntryLimit = 4096;
    private const int TarBlock = 512;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static readonly string CliPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wslc.exe");

    internal static ProcessStartInfo CreateCopyStartInfo(string sessionName, string containerId, string source)
    {
        var startInfo = new ProcessStartInfo(CliPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string arg in new[] { "--session", sessionName, "cp", "--quiet", $"{containerId}:{source}", "-" })
        {
            startInfo.ArgumentList.Add(arg);
        }
        return startInfo;
    }

    internal static async Task<byte[]> CopyAsync(string sessionName, string containerId, string source)
    {
        using var process = Process.Start(CreateCopyStartInfo(sessionName, containerId, source))
            ?? throw new InvalidOperationException("The WSL workspace copy did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<byte[]> archive = ReadBoundedAsync(process.StandardOutput.BaseStream, ArchiveLimit, "archive", timeout.Token);
        Task<byte[]> diagnostics = ReadBoundedAsync(process.StandardError.BaseStream, DiagnosticLimit, "diagnostics", timeout.Token);
        var pending = new List<Task> { archive, diagnostics, process.WaitForExitAsync(timeout.Token) };
        try
        {
            while (pending.Count != 0)
            {
                Task completed = await Task.WhenAny(pending).WaitAsync(timeout.Token);
                await completed;
                pending.Remove(completed);
            }
            if (process.ExitCode != 0)
            {
                throw new IOException(
                    $"Could not capture the stopped evaluator project (exit {process.ExitCode}): "
                    + Encoding.UTF8.GetString(await diagnostics).Trim());
            }
            return await archive;
        }
        catch (Exception exception)
        {
            Exception failure = exception is OperationCanceledException && timeout.IsCancellationRequested
                ? new TimeoutException("The WSL workspace copy exceeded its 20-second deadline.", exception)
                : exception;
            try
            {
                await timeout.CancelAsync();
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            catch (Exception cleanupError)
            {
                throw new IOException($"{failure.Message} Local copy cleanup failed: {cleanupError.Message}",
                    new AggregateException(failure, cleanupError));
            }
            if (failure is TimeoutException)
            {
                throw failure;
            }
            throw;
        }
    }

    internal static async Task<string> RetainAsync(byte[] archive, string artifactDirectory)
    {
        ValidateArchive(archive);
        string path = Path.Combine(artifactDirectory, "workspace.tar");
        string stagingPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(stagingPath, archive);
            File.Move(stagingPath, path);
        }
        catch
        {
            File.Delete(stagingPath);
            throw;
        }
        return path;
    }

    private static void ValidateArchive(ReadOnlySpan<byte> archive)
    {
        if (archive.Length < 3 * TarBlock || archive.Length > ArchiveLimit || archive.Length % TarBlock != 0)
        {
            throw new InvalidDataException("The workspace archive has an invalid size or incomplete tar blocks.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        int offset = 0;
        while (offset <= archive.Length - 2 * TarBlock)
        {
            ReadOnlySpan<byte> header = archive.Slice(offset, TarBlock);
            if (header.IndexOfAnyExcept((byte)0) < 0)
            {
                if (names.Count == 0 || archive[offset..].IndexOfAnyExcept((byte)0) >= 0)
                {
                    throw new InvalidDataException("The workspace archive has no root directory or has trailing data.");
                }
                return;
            }

            // Accept only the ordinary USTAR records emitted for the pinned workspace fixture.
            if (!header[257..263].SequenceEqual("ustar\0"u8) || !header[263..265].SequenceEqual("00"u8)
                || header[156] is not ((byte)'0' or (byte)'5')
                || header.Slice(157, 100).IndexOfAnyExcept((byte)0) >= 0 || names.Count == EntryLimit)
            {
                throw new InvalidDataException("The workspace archive contains an unsupported entry type or too many entries.");
            }

            bool directory = header[156] == (byte)'5';
            long length = ReadOctal(header.Slice(124, 12));
            if (ReadOctal(header.Slice(148, 8)) != Checksum(header) || length < 0 || length > FileLimit
                || (directory && length != 0))
            {
                throw new InvalidDataException("The workspace archive contains a corrupt or oversized entry.");
            }
            int dataOffset = offset + TarBlock;
            int paddedLength = ((int)length + TarBlock - 1) / TarBlock * TarBlock;
            offset = dataOffset + paddedLength;
            if (offset > archive.Length - 2 * TarBlock)
            {
                throw new InvalidDataException("The workspace archive has incomplete file data or end blocks.");
            }
            if (archive.Slice(dataOffset + (int)length, paddedLength - (int)length).IndexOfAnyExcept((byte)0) >= 0)
            {
                throw new InvalidDataException("The workspace archive has nonzero file padding.");
            }

            string name = ReadName(header[..100]);
            string prefix = ReadName(header.Slice(345, 155));
            if (name.Length == 0)
            {
                throw new InvalidDataException("The workspace archive has an empty entry name.");
            }
            if (prefix.Length != 0) name = $"{prefix}/{name}";
            if (directory && name.EndsWith('/')) name = name[..^1];

            int parent = name.LastIndexOf('/');
            if (names.Count == 0 ? name != "workspace" || !directory
                : parent < 0 || !directories.Contains(name[..parent]))
            {
                throw new InvalidDataException("The workspace archive contains an entry outside its directory tree.");
            }
            if (!name.IsNormalized() || name.Split('/').Any(segment => !IsPortableName(segment))
                || !names.Add(name))
            {
                throw new InvalidDataException("The workspace archive contains an invalid or duplicate entry.");
            }
            if (directory) directories.Add(name);
        }
        throw new InvalidDataException("The workspace archive is missing complete end-of-archive blocks.");
    }

    private static string ReadName(ReadOnlySpan<byte> field)
    {
        int end = field.IndexOf((byte)0);
        if (end >= 0 && field[end..].IndexOfAnyExcept((byte)0) >= 0)
        {
            throw new InvalidDataException("The workspace archive has an invalid name field.");
        }
        try
        {
            return StrictUtf8.GetString(end < 0 ? field : field[..end]);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("The workspace archive has a non-UTF-8 name.", exception);
        }
    }

    private static long ReadOctal(ReadOnlySpan<byte> field)
    {
        field = field.TrimStart((byte)' ');
        int digits = 0;
        long value = 0;
        while (digits < field.Length && field[digits] is >= (byte)'0' and <= (byte)'7')
        {
            value = value * 8 + field[digits++] - '0';
        }
        return digits != 0 && digits < field.Length && field[digits..].IndexOfAnyExcept((byte)0, (byte)' ') < 0
            ? value : -1;
    }

    private static int Checksum(ReadOnlySpan<byte> header)
    {
        int checksum = 0;
        for (int index = 0; index < header.Length; index++)
        {
            checksum += index is >= 148 and < 156 ? ' ' : header[index];
        }
        return checksum;
    }

    private static bool IsPortableName(string segment)
    {
        if (segment.Length is 0 or > 255 || segment[^1] is '.' or ' '
            || segment.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c)))
        {
            return false;
        }
        string stem = segment.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "123456789\u00b9\u00b2\u00b3".Contains(stem[3]));
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, string label, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (count > limit - bytes.Length)
            {
                throw new InvalidDataException($"The WSL workspace copy {label} exceeded {limit} bytes.");
            }
            bytes.Write(buffer, 0, count);
        }
        return bytes.ToArray();
    }
}
