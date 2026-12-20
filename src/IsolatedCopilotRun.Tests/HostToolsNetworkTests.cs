using System.Net;
using System.Net.Sockets;
using Microsoft.WSL.Containers;
using WslContainerFeasibility;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

public sealed class HostToolsNetworkTests(ITestOutputHelper output)
{
    [WslFact]
    public async Task Bash_EnforcesBlockedAndUnrestrictedExecutorNetworking()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        output.WriteLine($"Windows: {Environment.OSVersion.Version}");
        output.WriteLine($"WSL:\n{await WslFixtureRunner.ReadWslVersionAsync(token)}");

        string root = Directory.CreateTempSubdirectory("icr-network-").FullName;
        try
        {
            string workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);
            string images = Path.Combine(AppContext.BaseDirectory, "images");
            var image = await RunImages.PrepareAsync("executor.Dockerfile",
                [Path.Combine(images, "drop-workload"), Path.Combine(images, "check-state"), Path.Combine(images, "confine-workspace")],
                "", "comparemodels-task-hosttools", output.WriteLine, token);
            string name = $"cmt-{Guid.NewGuid():N}"[..16];
            using var session = Wsl.StartSession(name, Path.Combine(root, "session"));
            try
            {
                await Wsl.LoadImageAsync(session, image, token);
                using var bridged = Wsl.CreateRoleContainer(session, image, $"{name}-bridge", ContainerNetworkingMode.Bridged,
                    [new ContainerVolume(workspace, PermissionPolicy.Workspace, false)]);
                using var isolated = Wsl.CreateRoleContainer(session, image, $"{name}-none", ContainerNetworkingMode.None,
                    [new ContainerVolume(workspace, PermissionPolicy.Workspace, false)]);
                AssertNetworkMode(bridged, "bridge");
                AssertNetworkMode(isolated, "none");
                var bridgedTools = HostToolHandlers.ForExecutor(bridged, new EvidenceStore(Path.Combine(root, "bridge")));
                var isolatedTools = HostToolHandlers.ForExecutor(isolated, new EvidenceStore(Path.Combine(root, "none")));

                var resolution = await bridgedTools.BashAsync(
                    "getent hosts host.wslc.internal | awk '$1 ~ /^[0-9.]+$/ { print $1; exit }'", 10, token);
                Assert.Equal("completed", resolution.Status);
                Assert.True(IPAddress.TryParse(resolution.Output.Trim(), out var address)
                    && address.AddressFamily == AddressFamily.InterNetwork, $"No host IPv4 address: {resolution.Output}");

                using var permitted = new LoopbackEndpoint();
                using var denied = new LoopbackEndpoint();
                await AssertReachableAsync(bridgedTools, address, permitted, "bridge permitted", token);
                await AssertReachableAsync(bridgedTools, address, denied, "bridge denied target before", token);

                var request = denied.WaitForRequestAsync(TimeSpan.FromSeconds(15));
                var blocked = await ProbeAsync(isolatedTools, address, denied.Port, "none denied", token);
                Assert.Equal("failed", blocked.Status);
                Assert.Equal(42, blocked.ExitCode);
                Assert.Contains("Network is unreachable", blocked.Output, StringComparison.Ordinal);
                Assert.False(await request, "The Windows listener accepted a connection from the None executor.");

                await AssertReachableAsync(bridgedTools, address, denied, "bridge denied target after", token);
            }
            finally
            {
                session.Terminate();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private void AssertNetworkMode(Container container, string expected)
    {
        string? mode = Wsl.Inspect(container).GetProperty("HostConfig").GetProperty("NetworkMode").GetString();
        output.WriteLine($"Inspected network mode: {mode}");
        Assert.Equal(expected, mode);
    }

    private async Task AssertReachableAsync(HostToolHandlers tools, IPAddress address, LoopbackEndpoint endpoint,
        string label, CancellationToken token)
    {
        var request = endpoint.WaitForRequestAsync(TimeSpan.FromSeconds(15));
        var reached = await ProbeAsync(tools, address, endpoint.Port, label, token);
        Assert.Equal("completed", reached.Status);
        Assert.EndsWith("\r\n\r\nOK", reached.Output, StringComparison.Ordinal);
        Assert.True(await request, "The Windows listener did not observe the reported connection.");
    }

    private async Task<HostToolResult> ProbeAsync(HostToolHandlers tools, IPAddress address, int port, string label, CancellationToken token)
    {
        var result = await tools.BashAsync(
            $"export LC_ALL=C; exec 3<>/dev/tcp/{address}/{port} || exit 42; " +
            "printf 'GET / HTTP/1.0\\r\\n\\r\\n' >&3 && cat <&3", 10, token);
        output.WriteLine($"{label} {address}:{port}: {result.Status}, exit={result.ExitCode}, {result.Reason}\n{result.Output}");
        return result;
    }
}
