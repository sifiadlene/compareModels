using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace IsolatedCopilotRun;

public sealed record PreparedImage(string Tag, string ImageId, string TarPath, string TarSha256);

/// <summary>Builds the agent and Task images with <c>wslc build</c> and exports them as tars.</summary>
public static class RunImages
{
    public static string WslcPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wslc.exe");

    public static string CacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "compareModels", "IsolatedRun", "cache");

    internal static Task<PreparedImage> PrepareTaskImageAsync(
        string packages, string repository, Action<string> log, CancellationToken cancellationToken,
        string? runImageDirectory = null, bool cacheOnly = false)
    {
        string images = Path.Combine(AppContext.BaseDirectory, "images");
        return PrepareAsync("executor.Dockerfile",
            [.. new[] { "drop-workload", "check-state", "confine-workspace" }.Select(file => Path.Combine(images, file))],
            packages, repository, log, cancellationToken, runImageDirectory, cacheOnly);
    }

    public static async Task<PreparedImage> PrepareAsync(
        string dockerfile,
        IReadOnlyList<string> files,
        string packages,
        string repository,
        Action<string> log,
        CancellationToken cancellationToken,
        string? runImageDirectory = null,
        bool cacheOnly = false)
    {
        string imagesDirectory = Path.Combine(AppContext.BaseDirectory, "images");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(Encoding.UTF8.GetBytes($"packages={packages}\n"));
        string context = Directory.CreateTempSubdirectory("compareModels-build-").FullName;
        try
        {
            foreach (string file in files.Append(Path.Combine(imagesDirectory, dockerfile)))
            {
                string target = Path.Combine(context, Path.GetFileName(file));
                File.Copy(file, target);
                digest.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file) + "\n"));
                await using var stream = File.OpenRead(target);
                digest.AppendData(await SHA256.HashDataAsync(stream, cancellationToken));
            }

            string tag = $"{repository}:{Convert.ToHexStringLower(digest.GetHashAndReset())[..16]}";
            string outputDirectory = runImageDirectory ?? Path.Combine(CacheDirectory, "images");
            string tarPath = Path.Combine(outputDirectory, tag.Replace(':', '-') + ".tar");
            string idPath = tarPath + ".id";
            if (runImageDirectory is null && File.Exists(tarPath) && File.Exists(idPath))
            {
                log($"Reusing cached image {tag}.");
                return new(tag, (await File.ReadAllTextAsync(idPath, cancellationToken)).Trim(), tarPath,
                    await HashFileAsync(tarPath, cancellationToken));
            }
            if (cacheOnly)
            {
                throw new FileNotFoundException("The required prepared Task image is not in the app cache.");
            }

            Directory.CreateDirectory(outputDirectory);
            string iidFile = Path.Combine(context, "iid");
            log($"Building {tag} with wslc build...");
            await WslcAsync(cancellationToken, "build", "--progress", "plain", "-f",
                Path.Combine(context, dockerfile), "-t", tag, "--iidfile", iidFile,
                "--build-arg", $"TASK_PACKAGES={packages}", context);
            string imageId = (await File.ReadAllTextAsync(iidFile, cancellationToken)).Trim();
            string partial = tarPath + ".partial";
            await WslcAsync(cancellationToken, "save", "-o", partial, tag);
            File.Move(partial, tarPath, overwrite: true);
            if (runImageDirectory is null)
            {
                await File.WriteAllTextAsync(idPath, imageId, cancellationToken);
            }
            return new(tag, imageId, tarPath, await HashFileAsync(tarPath, cancellationToken));
        }
        finally
        {
            Directory.Delete(context, recursive: true);
        }
    }

    public static async Task<string> WslcAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(WslcPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("wslc did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        string text = await output + await error;
        if (process.ExitCode != 0)
        {
            string tail = text.Length > 4000 ? text[^4000..] : text;
            throw new InvalidOperationException($"wslc {arguments[0]} failed ({process.ExitCode}): {tail}");
        }

        return text;
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }
}
