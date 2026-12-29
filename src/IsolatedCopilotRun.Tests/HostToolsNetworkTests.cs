using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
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
        var (address, _) = await new ServiceAllowlist(SdkRuntimeGate.ServiceHosts)
            .ResolveAsync(SdkRuntimeGate.ServiceHosts[^1], token);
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
            SdkRuntimeGate.ServiceHosts.Select((_, i) => ($"svc_{i}", "HTTP/1.1 200"))
                .Concat([("svc_port", "HTTP/1.1 403"), ("svc_unknown", "HTTP/1.1 403"), ("svc_ipv4", "HTTP/1.1 403")])
                .ToDictionary(),
            ["svc_direct_service", "svc_direct_public", "svc_direct_ipv6", "svc_dns"]);
        output.WriteLine($"agent observations: {observed}");
        output.WriteLine(SdkRuntimeGate.SummarizeDecisions(proxy.Decisions).ToJsonString());
        SdkRuntimeGate.VerifyServiceDecisions(proxy.Decisions);
        Assert.All(SdkRuntimeGate.ServiceHosts, host => Assert.Contains(proxy.Decisions,
            d => d.Allowed && d.Host == host && d.ResolvedAddress is not null));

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
