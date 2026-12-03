using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using Microsoft.WSL.Containers;
using Xunit;
using static WslContainerFeasibility.ContainerOperations;

namespace WslContainerFeasibility.Tests;

public sealed class WslCliCaptureSpikeTests
{
    [Fact]
    public async Task GivenSdkCreatedContainer_WhenCapturedWithWslc_StoppedArchivePreservesProjectSymlink()
    {
        string sessionName = $"CompareModels-CliCapture-{Guid.NewGuid():N}";
        string storagePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "compareModels", "Feasibility", "test-controls", Guid.NewGuid().ToString("N"));
        string artifactsPath = Path.Combine(Path.GetTempPath(), "compareModels-cli-capture", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        Directory.CreateDirectory(artifactsPath);

        using var session = new Session(new SessionSettings(sessionName, storagePath)
        {
            CpuCount = 1,
            MemorySizeInMB = 512
        });
        bool sessionStarted = false;
        Container? container = null;
        try
        {
            session.Start();
            sessionStarted = true;
            await WslFixtureRunner.PullImageAsync(session, CancellationToken.None);

            var settings = new ContainerSettings(ImageReference)
            {
                Name = $"compare-models-cli-capture-{Guid.NewGuid():N}",
                InitProcess = new ProcessSettings
                {
                    CommandLine =
                    [
                        "/bin/sh", "-c",
                        "mkdir -p /workspace && printf 'capture-ok\\n' > /workspace/sample.txt"
                            + " && ln -s /etc/passwd /workspace/escape-link && sleep 600"
                    ],
                    OutputMode = ProcessOutputMode.Event
                },
                NetworkingMode = ContainerNetworkingMode.None,
                EnableAutoRemove = false,
                EnableGpu = false,
                Privileged = false,
                CapabilityDrops = ["ALL"]
            };
            container = session.CreateContainer(settings);
            container.Start();

            var readiness = await WslFixtureRunner.RunProcessAsync(
                container,
                ["/bin/sh", "-c", "test \"$(cat /workspace/sample.txt)\" = capture-ok && test -L /workspace/escape-link"],
                TimeSpan.FromSeconds(15),
                CancellationToken.None);
            Assert.Equal(0, readiness.ExitCode);

            using var inspection = JsonDocument.Parse(container.Inspect());
            string containerId = inspection.RootElement.GetProperty("Id").GetString()!;
            Assert.Matches("^[0-9a-f]{64}$", containerId);

            string[] longCommand = ["--session", sessionName, "exec", containerId, "/bin/sleep", "600"];
            await Assert.ThrowsAsync<TimeoutException>(
                () => RunWslcAsync(longCommand, TimeSpan.FromMilliseconds(250)));
            using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250)))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => RunWslcAsync(longCommand, TimeSpan.FromSeconds(10), cancellation.Token));
            }

            string runningExportPath = Path.Combine(artifactsPath, "running.tar");
            var runningExport = await RunWslcAsync(
                ["--session", sessionName, "export", "--output", runningExportPath, containerId],
                TimeSpan.FromSeconds(20));
            Assert.NotEqual(0, runningExport.ExitCode);
            Assert.False(File.Exists(runningExportPath) && new FileInfo(runningExportPath).Length > 0);

            container.Stop(Signal.SIGKILL, TimeSpan.FromSeconds(5));
            Assert.NotEqual(ContainerState.Running, container.State);

            var missingProject = await RunWslcAsync(
                ["--session", sessionName, "cp", "--quiet", $"{containerId}:/missing-workspace", "-"],
                TimeSpan.FromSeconds(20));
            Assert.NotEqual(0, missingProject.ExitCode);

            var projectCopy = await RunWslcAsync(
                ["--session", sessionName, "cp", "--quiet", $"{containerId}:/workspace", "-"],
                TimeSpan.FromSeconds(20));
            Assert.Equal(0, projectCopy.ExitCode);
            AssertProjectArchive(projectCopy.StandardOutput);

            string stoppedExportPath = Path.Combine(artifactsPath, "stopped.tar");
            var stoppedExport = await RunWslcAsync(
                ["--session", sessionName, "export", "--output", stoppedExportPath, containerId],
                TimeSpan.FromSeconds(20));
            Assert.Equal(0, stoppedExport.ExitCode);
            Assert.True(File.Exists(stoppedExportPath));
            AssertProjectArchive(await File.ReadAllBytesAsync(stoppedExportPath));
        }
        finally
        {
            if (container is not null)
            {
                StopAndDeleteContainer(container);
                container.Dispose();
            }
            if (sessionStarted)
            {
                session.Terminate();
            }
            Directory.Delete(storagePath, recursive: true);
            Directory.Delete(artifactsPath, recursive: true);
        }
    }

    private static async Task<(int ExitCode, byte[] StandardOutput, string StandardError)> RunWslcAsync(
        string[] arguments,
        TimeSpan limit,
        CancellationToken cancellationToken = default)
    {
        string wslcPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wslc.exe");
        var startInfo = new ProcessStartInfo(wslcPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new System.Diagnostics.Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("The WSL container CLI did not start.");
        }

        using var standardOutput = new MemoryStream();
        Task outputRead = process.StandardOutput.BaseStream.CopyToAsync(standardOutput);
        Task<string> errorRead = process.StandardError.ReadToEndAsync();
        using var limitToken = new CancellationTokenSource(limit);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, limitToken.Token);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            await Task.WhenAll(outputRead, errorRead);
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            throw new TimeoutException($"wslc exceeded its {limit.TotalSeconds:0.#}-second limit.");
        }

        await Task.WhenAll(outputRead, errorRead);
        return (process.ExitCode, standardOutput.ToArray(), await errorRead);
    }

    private static void AssertProjectArchive(byte[] archive)
    {
        Assert.NotEmpty(archive);
        using var stream = new MemoryStream(archive);
        using var tar = new TarReader(stream);
        bool sampleFound = false;
        bool symlinkFound = false;
        TarEntry? entry;
        while ((entry = tar.GetNextEntry()) is not null)
        {
            string[] pathParts = entry.Name.Replace('\\', '/').Split('/');
            Assert.DoesNotContain("..", pathParts);
            Assert.False(entry.Name.StartsWith("/", StringComparison.Ordinal));

            if (entry.Name.EndsWith("sample.txt", StringComparison.Ordinal))
            {
                Assert.NotNull(entry.DataStream);
                using var reader = new StreamReader(entry.DataStream, Encoding.UTF8);
                Assert.Equal("capture-ok\n", reader.ReadToEnd());
                sampleFound = true;
            }
            if (entry.Name.EndsWith("escape-link", StringComparison.Ordinal))
            {
                Assert.Equal(TarEntryType.SymbolicLink, entry.EntryType);
                Assert.Equal("/etc/passwd", entry.LinkName);
                symlinkFound = true;
            }
        }

        Assert.True(sampleFound, "The captured archive did not include the expected workspace file.");
        Assert.True(symlinkFound, "The captured archive did not preserve the workspace symlink as a link.");
    }
}
