using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ComparisonCore;
using Microsoft.Mxc.Sdk.V1;
using MxcTaskNetwork;
using Xunit;
using Xunit.Abstractions;

namespace IsolatedCopilotRun.Tests;

public sealed class HostToolsNetworkTests(ITestOutputHelper output)
{
    [WslFact]
    public async Task Bash_EnforcesDeniedExecutorNetworkingAgainstAProxiedControl()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        Assert.Null(MxcTaskNetwork.TaskNetworkPolicy.GetUnsupportedReason());
        output.WriteLine($"Windows: {Environment.OSVersion.Version}");
        output.WriteLine($"WSL:\n{await MxcRoles.ReadWslVersionAsync(token)}");

        string root = Directory.CreateTempSubdirectory("icr-network-").FullName;
        var image = await RunImages.PrepareTaskImageAsync("", "comparemodels-task-hosttools", output.WriteLine, token);
        var hostAddress = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var target = new Listener(hostAddress);
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse([$"{hostAddress}:{target.Port}"]));

        // MXC 1.3.0 WSLc gives workloads no default route even with egress allowed, and lifecycle provisioning
        // rejects the proxy runtime config, so the only reachable path is a one-shot workload under the #49 proxy.
        await AssertControlReachesAsync(image, root, proxy, target, "control before", token);

        var blocked = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token);
        try
        {
            var tools = HostToolHandlers.ForExecutor(blocked, new EvidenceStore(Path.Combine(root, "blocked")));
            int before = target.Hits;
            foreach (var (label, endpoint) in new[]
            {
                ("blocked direct target", $"{target.Address}/{target.Port}"),
                ("blocked proxy address", $"{proxy.ProxyUri.Host}/{proxy.ProxyUri.Port}"),
                ("blocked public address", "1.1.1.1/443"),
            })
            {
                var refused = await tools.BashAsync(
                    $"exec 3<>/dev/tcp/{endpoint} || exit 42; printf 'GET http://{target.Address}:{target.Port}/ HTTP/1.0\\r\\n\\r\\n' >&3; cat <&3", 10, token);
                output.WriteLine($"{label} {endpoint}: {refused.Status}, exit={refused.ExitCode}, {refused.Reason}\n{refused.Output}");
                Assert.Equal("failed", refused.Status);
                Assert.Equal(42, refused.ExitCode);
            }
            var interfaces = await tools.BashAsync(
                "echo default_routes=$(awk 'NR>1 && $2==\"00000000\"' /proc/net/route | wc -l); " +
                "echo ipv6_addresses=$(grep -v ' lo$' /proc/net/if_inet6 2>/dev/null | wc -l)", 10, token);
            output.WriteLine($"blocked executor interfaces: {interfaces.Output}");
            Assert.Contains("default_routes=0", interfaces.Output);
            Assert.Contains("ipv6_addresses=0", interfaces.Output);
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            Assert.Equal(before, target.Hits);
        }
        finally
        {
            blocked.Dispose();
            output.WriteLine("Blocked executor stopped and deprovisioned.");
        }

        await AssertControlReachesAsync(image, root, proxy, target, "control after", token);
        output.WriteLine($"listener hits: {target.Hits}\n{string.Join('\n', proxy.Decisions)}");
        Assert.Equal(2, target.Hits);
        Directory.Delete(root, recursive: true);
    }

    [WslFact]
    public async Task AgentWorkload_ReachesOnlyTheAllowlistedFixtureThroughTheProxy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        Assert.Null(TaskNetworkPolicy.GetUnsupportedReason());
        string root = Directory.CreateTempSubdirectory("icr-agent-network-").FullName;
        var image = await SdkRuntimeGate.PrepareImageAsync(Path.Combine(root, "image"), token);
        var hostAddress = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var fixture = new Listener(hostAddress);
        using var unconfigured = new Listener(hostAddress);
        string allowed = $"{hostAddress}:{fixture.Port}", denied = $"{hostAddress}:{unconfigured.Port}";
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse([allowed]));

        // Runs as the workload user while the runtime listens. Each probe reports a refusal distinctly from exit 127.
        string probe = $$"""
            p=${http_proxy#http://}; p=${p%/}; ph=${p%:*}; pp=${p##*:}
            echo proxy_env=${ph:+set}
            req() { exec 3<>"/dev/tcp/$ph/$pp" || { echo "$1=noconnect"; return; }; printf '%s\r\nHost: fixture\r\nConnection: close\r\n\r\n' "$2" >&3; IFS= read -r l <&3; exec 3<&-; l=${l%$'\r'}; echo "$1=${l:0:12}"; }
            req fixture "GET http://{{allowed}}/ HTTP/1.1"
            req unconfigured "GET http://{{denied}}/ HTTP/1.1"
            req copilot "CONNECT api.githubcopilot.com:443 HTTP/1.1"
            req github "CONNECT api.github.com:443 HTTP/1.1"
            direct() { timeout 5 bash -c 'exec 3<>"/dev/tcp/$0/$1"' "$2" "$3" 2>/dev/null; echo "$1=$?"; }
            direct direct_fixture {{hostAddress}} {{fixture.Port}}
            direct direct_public 1.1.1.1 443
            direct direct_ipv6 2606:4700:4700::1111 443
            command -v getent >/dev/null; echo getent_present=$?
            timeout 5 getent hosts api.githubcopilot.com >/dev/null 2>&1; echo dns=$?
            """;
        string diagnostics;
        await using (var agent = await MxcAgent.StartAsync(image, TaskNetworkPolicy.Allowlisted(proxy.ProxyUri),
            $"cm5-test-{Guid.NewGuid():N}", Path.Combine(root, "storage"), [Guid.NewGuid().ToString("N")],
            TimeSpan.FromMinutes(5), token, probe: probe))
        {
            diagnostics = agent.Diagnostics;
        }
        output.WriteLine($"agent probes:\n{diagnostics}");
        output.WriteLine($"listener hits: fixture={fixture.Hits}, unconfigured={unconfigured.Hits}");
        output.WriteLine(string.Join('\n', proxy.Decisions));
        output.WriteLine("Agent workload exited and relay listener closed; proxy and listeners disposed next.");

        string Value(string key) => diagnostics.Split('\n').Select(line => line.TrimEnd('\r'))
            .LastOrDefault(line => line.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? "";
        Assert.Equal("set", Value("proxy_env"));
        Assert.Equal("HTTP/1.1 200", Value("fixture"));
        Assert.Equal("HTTP/1.1 403", Value("unconfigured"));
        Assert.Equal("HTTP/1.1 403", Value("copilot"));
        Assert.Equal("HTTP/1.1 403", Value("github"));
        Assert.Equal("0", Value("getent_present"));
        foreach (string key in new[] { "direct_fixture", "direct_public", "direct_ipv6", "dns" })
        {
            Assert.True(int.TryParse(Value(key), out int code) && code is not 0 and not 127, $"{key}={Value(key)}");
        }
        Assert.Equal(1, fixture.Hits);
        Assert.Equal(0, unconfigured.Hits);

        var decisions = proxy.Decisions.ToArray();
        Assert.Equal(4, decisions.Length);
        var permitted = Assert.Single(decisions, d => d.Allowed);
        Assert.Equal((hostAddress.ToString(), fixture.Port), (permitted.Host, permitted.Port));
        Assert.Contains(decisions, d => !d.Allowed && d.Host == hostAddress.ToString() && d.Port == unconfigured.Port);
        Assert.Contains(decisions, d => !d.Allowed && d.Host == "api.githubcopilot.com" && d.Reason == "hostname-not-supported");
        Assert.Contains(decisions, d => !d.Allowed && d.Host == "api.github.com" && d.Reason == "hostname-not-supported");
        Directory.Delete(root, recursive: true);
    }

    [WslFact]
    public async Task AgentWorkload_TunnelsOnlyToPinnedServiceHostsAndExecutorHasNoServiceRoute()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        Assert.Null(TaskNetworkPolicy.GetUnsupportedReason());
        string root = Directory.CreateTempSubdirectory("icr-service-network-").FullName;
        var image = await SdkRuntimeGate.PrepareImageAsync(Path.Combine(root, "image"), token);
        var (address, _) = await new ServiceAllowlist([SdkRuntimeGate.InferenceHost])
            .ResolveAsync(SdkRuntimeGate.InferenceHost, token);
        Assert.NotNull(address);
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse(["192.0.2.1:443"]),
            new ServiceAllowlist(SdkRuntimeGate.ServiceHosts));

        // No credential is given; the probe only opens and closes tunnels, so no Copilot request is made.
        string diagnostics;
        await using (var agent = await MxcAgent.StartAsync(image, TaskNetworkPolicy.Allowlisted(proxy.ProxyUri),
            $"cm70-test-{Guid.NewGuid():N}", Path.Combine(root, "storage"), [Guid.NewGuid().ToString("N")],
            TimeSpan.FromMinutes(5), token, probe: SdkRuntimeGate.ServiceNetworkProbe(address.ToString())))
        {
            diagnostics = agent.Diagnostics;
        }
        var observed = SdkRuntimeGate.VerifyObservations(diagnostics, "Agent service",
            SdkRuntimeGate.ServiceExpectations(), SdkRuntimeGate.ServiceRefusals);
        output.WriteLine($"agent observations: {observed}");
        output.WriteLine(SdkRuntimeGate.SummarizeDecisions(proxy.Decisions).ToJsonString());
        SdkRuntimeGate.VerifyServiceDecisions(proxy.Decisions);
        Assert.All(SdkRuntimeGate.ServiceHosts, host => Assert.Contains(proxy.Decisions,
            d => d.Allowed && d.Host == host && d.ResolvedAddress is not null));
        Assert.Contains(proxy.Decisions, d => !d.Allowed && d.Host == SdkRuntimeGate.InferenceHost);

        var executorImage = await RunImages.PrepareTaskImageAsync("", "comparemodels-task-hosttools", output.WriteLine, token);
        var executor = await MxcExecutor.ProvisionAsync(executorImage, MxcRoles.DeniedNetwork, token);
        try
        {
            var probe = await executor.WorkloadProbeAsync(SdkRuntimeGate.TaskNetworkProbe(address.ToString()), token);
            var task = SdkRuntimeGate.VerifyObservations(probe.Output, "Task executor",
                new Dictionary<string, string> { ["task_proxy_env"] = "", ["task_default_routes"] = "0", ["task_ipv6_addresses"] = "0" },
                ["task_direct_service", "task_direct_public", "task_direct_ipv6", "task_dns"]);
            output.WriteLine($"executor observations: {task}");
        }
        finally
        {
            executor.Dispose();
        }
        Directory.Delete(root, recursive: true);
    }

    [WslFact]
    public async Task LifecycleExecutorCannotEnforceAllowlistedOrUnrestrictedTaskNetworking()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        output.WriteLine($"Windows: {Environment.OSVersion.Version}; MXC {MxcPlatform.NativeVersion}");
        output.WriteLine($"WSL:\n{await MxcRoles.ReadWslVersionAsync(token)}");
        var image = await RunImages.PrepareTaskImageAsync("", "comparemodels-task-hosttools", output.WriteLine, token);
        using var target = new Listener(HostAddress());
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse([$"{target.Address}:{target.Port}"]));

        // Allowlisted: the lifecycle executor that runs the Task workload refuses the proxy runtime config outright.
        Exception? refused = null;
        MxcExecutor? provisioned = null;
        try
        {
            provisioned = await MxcExecutor.ProvisionAsync(image, TaskNetworkPolicy.Allowlisted(proxy.ProxyUri), token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            refused = exception;
        }
        provisioned?.Dispose();
        output.WriteLine($"allowlisted lifecycle executor: {refused?.GetType().Name}: {refused?.Message}");
        Assert.Null(provisioned);
        // Only the unsupported-field refusal characterizes the route; any other backend failure must fail this test.
        Assert.Contains("unknown field", refused!.Message);
        Assert.Contains("runtimeConfig", refused.Message);

        // Unrestricted: allowing egress still leaves the workload without a default route, so nothing is reachable.
        var open = await MxcExecutor.ProvisionAsync(image, MxcRoles.EgressAllowedNetwork, token);
        try
        {
            var tools = HostToolHandlers.ForExecutor(open, new EvidenceStore(Directory.CreateTempSubdirectory("icr-open-").FullName));
            var probe = await tools.BashAsync(
                "echo default_routes=$(awk 'NR>1 && $2==\"00000000\"' /proc/net/route | wc -l); " +
                $"timeout 5 bash -c 'exec 3<>/dev/tcp/{target.Address}/{target.Port}' 2>/dev/null; echo target=$?; " +
                "timeout 5 bash -c 'exec 3<>/dev/tcp/1.1.1.1/443' 2>/dev/null; echo public=$?", 30, token);
            output.WriteLine($"egress-allowed lifecycle executor:\n{probe.Output}");
            Assert.Contains("default_routes=0", probe.Output);
            Assert.DoesNotContain("target=0", probe.Output);
            Assert.DoesNotContain("public=0", probe.Output);
        }
        finally
        {
            open.Dispose();
        }
        Assert.Equal(0, target.Hits);
        // Neither policy is offered, so a Configuration requesting one is refused instead of running blocked.
        var controls = ((ComparisonCore.IComparisonPreflight)new ComparisonPreflight(null)).DescribeControls();
        Assert.All(new[] { "Task network: allowlisted", "Task network: unrestricted" }, name =>
            Assert.Equal(ComparisonCore.ControlSupport.Unsupported, controls.Single(control => control.Name == name).Support));
    }

    [WslFact]
    public async Task LocalMcpServerRunsInATokenFreeNetworkDeniedWorkload()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        output.WriteLine($"Windows: {Environment.OSVersion.Version}; MXC {MxcPlatform.NativeVersion}");
        output.WriteLine($"WSL:\n{await MxcRoles.ReadWslVersionAsync(token)}");
        string root = Directory.CreateTempSubdirectory("icr-mcp-").FullName;
        string canary = $"cm-mcp-canary-{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable("COMPAREMODELS_MCP_CANARY", canary);
        var image = await ComparisonPreflight.PrepareImageAsync(output.WriteLine, token);
        using var target = new Listener(HostAddress());
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse([$"{target.Address}:{target.Port}"]));
        await AssertControlReachesAsync(image, root, proxy, target, "mcp control before", token);

        var state = new ComparisonSnapshot();
        state.Add(McpFixture.Path, new(false, Encoding.UTF8.GetBytes(McpFixture.Server)));
        state.Add("notes/greeting.txt", new(false, "expected"u8.ToArray()));
        // Task modules named like the standard library must not replace the host-owned driver's imports.
        state.Add("json.py", new(false, "raise SystemExit(9)\n"u8.ToArray()));
        state.Add("subprocess.py", new(false, "raise SystemExit(9)\n"u8.ToArray()));
        var evidence = new EvidenceStore(Path.Combine(root, "evidence"));
        evidence.AddSecret(canary);
        var ledger = new RunLedger($"cm5-test-{Guid.NewGuid():N}", Path.Combine(root, "evidence"));
        var workloads = new List<MxcExecutor>();
        var server = new McpServerSettings("notes", ["python3", McpFixture.Path], ["probe", "read_note"]);
        try
        {
            // The agent's executor is a separate role: what it writes is not visible to the MCP workload.
            var executor = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token, ledger: ledger);
            workloads.Add(executor);
            Assert.Equal(0, (await executor.WorkloadProbeAsync("printf x > /workspace/executor-marker", token)).ExitCode);

            var (bridge, report) = await ComparisonPreflight.StartMcpAsync(image, server, state, ledger, evidence, workloads, token);
            output.WriteLine($"MCP workload evidence: {report.ToJsonString()}");
            var workload = workloads[^1];
            Assert.Equal(["mcp_notes_probe", "mcp_notes_read_note"], bridge.Tools.Select(tool => tool.ModelName));
            Assert.Matches("^[0-9a-f]{64}$", bridge.Contract);
            McpTool Tool(McpBridge from, string name) => from.Tools.Single(tool => tool.Name == name);

            var read = await bridge.CallAsync(Tool(bridge, "read_note"), new() { ["key"] = "greeting" }, token);
            Assert.Equal(new HostToolResult("completed", "expected", 0, null), read);
            var missing = await bridge.CallAsync(Tool(bridge, "read_note"), new() { ["key"] = "absent" }, token);
            Assert.Equal(("failed", "MCP tool reported an error"), (missing.Status, missing.Reason));

            int before = target.Hits;
            var probe = await bridge.CallAsync(Tool(bridge, "probe"),
                new() { ["host"] = target.Address.ToString(), ["port"] = target.Port }, token);
            output.WriteLine($"server-side probe: {probe.Status} {probe.Reason}\n{probe.Output}");
            Assert.Equal("completed", probe.Status);
            var observed = JsonNode.Parse(probe.Output)!;
            Assert.Equal(1000, observed["uid"]!.GetValue<int>());
            Assert.Equal("/workspace", observed["cwd"]!.GetValue<string>());
            Assert.DoesNotContain(observed["env"]!.AsArray().Select(name => name!.GetValue<string>()), name =>
                new[] { "TOKEN", "GITHUB", "COPILOT", "CANARY", "PROXY", "SECRET" }.Any(fragment =>
                    name.Contains(fragment, StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(("denied", "denied", false), (observed["workspace_file"]!.GetValue<string>(),
                observed["workspace_new"]!.GetValue<string>(), observed["executor_marker"]!.GetValue<bool>()));
            foreach (string key in new[] { "listener", "public", "ipv6" })
            {
                Assert.StartsWith("refused:", observed[key]!.GetValue<string>());
            }
            Assert.Equal(("failed", 0), (observed["dns"]!.GetValue<string>(), observed["default_routes"]!.GetValue<int>()));
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            Assert.Equal(before, target.Hits);

            McpBridge Variant(McpServerSettings settings) => new(settings, (commandLine, standardInput, limit, cancel) =>
                workload.RunToolAsync(commandLine, standardInput, limit, cancel, requireUtf8: true), workload.KillWorkloadAsync, evidence);
            var again = Variant(server);
            await again.ListAsync(token);
            Assert.Equal(bridge.Contract, again.Contract);
            // A paged listing is followed through its cursors and admits the same contract.
            var paged = Variant(server with { Command = ["python3", McpFixture.Path, "--paged"] });
            await paged.ListAsync(token);
            Assert.Equal(bridge.Contract, paged.Contract);
            foreach (var (settings, expected) in new (McpServerSettings, string)[]
            {
                (server with { Command = ["python3", McpFixture.Path, "--malformed"] }, "returned a malformed reply"),
                (server with { Command = ["python3", McpFixture.Path, "--crash"] }, "closed before responding"),
                (server with { Command = ["python3", McpFixture.Path, "--huge"] }, "produced more output"),
                (server with { Command = ["python3", McpFixture.Path, "--paged-v1"] }, "returned a malformed reply"),
                (server with { Command = ["/nonexistent/mcp-server"] }, "its command was not found"),
                (server with { AllowedTools = ["delete_everything"] }, "does not offer allowlisted tool 'delete_everything'"),
                (server with { Contract = new string('0', 64) }, "changed since it was admitted")
            })
            {
                var refusal = await Assert.ThrowsAsync<ComparisonCore.ComparisonBlockedException>(() => Variant(settings).ListAsync(token));
                output.WriteLine($"{string.Join(' ', settings.Command)}: {refusal.Message}");
                Assert.Contains(expected, refusal.Message);
            }

            var chatty = Variant(server with { Command = ["python3", McpFixture.Path, "--chatty"] });
            await chatty.ListAsync(token);
            Assert.Equal("client=-32601\nexpected",
                (await chatty.CallAsync(Tool(chatty, "read_note"), new() { ["key"] = "greeting" }, token)).Output);

            var slow = Variant(server with { Command = ["python3", McpFixture.Path, "--slow"] });
            await slow.ListAsync(token);
            Assert.Equal("timed out after 60 seconds",
                (await slow.CallAsync(Tool(slow, "read_note"), new() { ["key"] = "greeting" }, token)).Reason);
            // A timed-out server is stopped; the next call starts a fresh one and still works.
            Assert.Equal(read, await bridge.CallAsync(Tool(bridge, "read_note"), new() { ["key"] = "greeting" }, token));

            // Cancelling a call loses the role, so it runs last; release must still be proven.
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancel.CancelAfter(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                slow.CallAsync(Tool(slow, "read_note"), new() { ["key"] = "greeting" }, cancel.Token));
        }
        finally
        {
            Environment.SetEnvironmentVariable("COMPAREMODELS_MCP_CANARY", null);
            foreach (var role in workloads)
            {
                role.Dispose();
            }
            Assert.True(ledger.Close());
            output.WriteLine("Executor and MCP workload released and verified absent.");
        }
        await AssertControlReachesAsync(image, root, proxy, target, "mcp control after", token);
        Assert.Equal(2, target.Hits);
        Assert.DoesNotContain(canary, string.Join('\n', Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file => file.StartsWith(Path.Combine(root, "evidence"), StringComparison.Ordinal)).Select(File.ReadAllText)));
        Directory.Delete(root, recursive: true);
    }

    private static IPAddress HostAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address)
        .First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

    private async Task AssertControlReachesAsync(
        PreparedImage image, string root, AllowlistProxy proxy, Listener target, string label, CancellationToken token)
    {
        int before = target.Hits;
        string storage = Directory.CreateDirectory(Path.Combine(root, label.Replace(' ', '-'))).FullName;
        var result = await MxcContainer.RunAsync(new ContainerRequest(
            "/bin/bash -c 'p=${http_proxy#http://}; p=${p%/}; exec 3<>/dev/tcp/${p%:*}/${p##*:} || exit 42; " +
            $"printf \"GET http://{target.Address}:{target.Port}/ HTTP/1.0\\r\\n\\r\\n\" >&3; cat <&3'")
        {
            Containment = new Containment.Wslc { Image = image.Tag, ImageTarPath = image.TarPath, StoragePath = storage },
            Network = TaskNetworkPolicy.Allowlisted(proxy.ProxyUri),
            TimeoutMs = 120_000,
        });
        output.WriteLine($"{label}: exit={result.ExitCode}\n{result.Stdout}\n{result.Stderr}");
        Assert.Equal(0, result.ExitCode);
        Assert.EndsWith("\r\n\r\nOK", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(before + 1, target.Hits);
    }

    /// <summary>A test-owned HTTP listener on a non-loopback host address that counts accepted connections.</summary>
    private sealed class Listener : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serve;
        private int _hits;

        public Listener(IPAddress address)
        {
            _listener = new TcpListener(address, 0);
            _listener.Start();
            Address = address;
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serve = Task.Run(ServeAsync);
        }

        public IPAddress Address { get; }

        public int Port { get; }

        public int Hits => Volatile.Read(ref _hits);

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    int length = 0;
                    while (length < buffer.Length && buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(length), _stop.Token);
                        if (read == 0)
                        {
                            break;
                        }
                        length += read;
                    }
                    Interlocked.Increment(ref _hits);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"), _stop.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException)
                {
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _serve.Wait(TimeSpan.FromSeconds(5));
            _stop.Dispose();
        }
    }
}
