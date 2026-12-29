using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Microsoft.Mxc.Sdk.V1;
using Xunit;
using Xunit.Abstractions;

namespace MxcTaskNetwork.Tests;

public sealed class WslcFactAttribute : FactAttribute
{
    public WslcFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("COMPAREMODELS_WSL_TESTS") != "1")
            Skip = "Set COMPAREMODELS_WSL_TESTS=1 to run against MXC WSLc.";
    }
}

public sealed class EndpointAllowlistTests
{
    [Theory]
    [InlineData("203.0.113.7", 443, true, "allowlisted")]
    [InlineData("203.0.113.7", 80, false, "not-allowlisted")]
    [InlineData("198.51.100.200", 8080, true, "allowlisted")]
    [InlineData("198.51.101.1", 8080, false, "not-allowlisted")]
    [InlineData("example.com", 443, false, "hostname-not-supported")]
    [InlineData("[2001:db8::1]", 443, false, "ipv6-not-supported")]
    [InlineData("0203.0.113.7", 443, false, "hostname-not-supported")]
    public void Evaluate_MatchesOnlyIpv4CidrAndPort(string host, int port, bool allowed, string reason)
    {
        var allowlist = EndpointAllowlist.Parse(["203.0.113.7:443", "198.51.100.0/24:8080"]);

        Assert.Equal(new AllowlistDecision(allowed, reason), allowlist.Evaluate(host, port));
    }

    [Theory]
    [InlineData("example.com:443")]
    [InlineData("2001:db8::/32:443")]
    [InlineData("203.0.113.7")]
    [InlineData("203.0.113.7:0")]
    [InlineData("203.0.113.0/33:443")]
    public void Parse_RejectsUnprovableEntries(string entry)
    {
        Assert.Throws<FormatException>(() => EndpointAllowlist.Parse([entry]));
    }

    [Fact]
    public void Parse_RejectsEmptyAllowlist()
    {
        Assert.Throws<FormatException>(() => EndpointAllowlist.Parse([]));
    }
}

public sealed class AllowlistProxyTests
{
    [Fact]
    public async Task Proxy_ForwardsAllowedRequestsAndRefusesOthers()
    {
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int port = ((IPEndPoint)upstream.LocalEndpoint).Port;
        var served = ServeOnceAsync(upstream);
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse([$"127.0.0.1:{port}"]));

        var allowed = await SendAsync(proxy.ProxyUri, $"POST http://127.0.0.1:{port}/mcp HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\n\r\n{{}}");
        var hostname = await SendAsync(proxy.ProxyUri, $"GET http://localhost:{port}/ HTTP/1.1\r\nHost: x\r\n\r\n");
        var otherPort = await SendAsync(proxy.ProxyUri, $"CONNECT 127.0.0.1:{port + 1} HTTP/1.1\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 200 OK", allowed);
        Assert.Equal("POST /mcp HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\n\r\n{}", await served);
        Assert.StartsWith("HTTP/1.1 403", hostname);
        Assert.StartsWith("HTTP/1.1 403", otherPort);
        Assert.Equal(
            [new ProxyDecision("POST", "127.0.0.1", port, true, "allowlisted"),
             new ProxyDecision("GET", "localhost", port, false, "hostname-not-supported"),
             new ProxyDecision("CONNECT", "127.0.0.1", port + 1, false, "not-allowlisted")],
            proxy.Decisions.ToArray());
    }

    [Fact]
    public async Task Dispose_ClosesConnectionsThatNeverSendARequest()
    {
        var proxy = new AllowlistProxy(EndpointAllowlist.Parse(["127.0.0.1:9"]));
        using var idle = new TcpClient();
        await idle.ConnectAsync(proxy.ProxyUri.Host, proxy.ProxyUri.Port);

        await proxy.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, await idle.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static async Task<string> ServeOnceAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var received = new StringBuilder();
        var buffer = new byte[1024];
        while (!received.ToString().EndsWith("{}", StringComparison.Ordinal))
            received.Append(Encoding.Latin1.GetString(buffer, 0, await stream.ReadAsync(buffer)));
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
        return received.ToString();
    }

    private static async Task<string> SendAsync(Uri proxy, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(proxy.Host, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(request));
        var buffer = new byte[1024];
        return Encoding.Latin1.GetString(buffer, 0, await stream.ReadAsync(buffer));
    }

    [Fact]
    public async Task Proxy_RefusesServiceHostsOutsideConnect443OrResolvedToNonPublicAddresses()
    {
        var services = new ServiceAllowlist(["api.example.test"],
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("140.82.112.6") }));
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse(["192.0.2.1:443"]), services);
        await using var privateOnly = new AllowlistProxy(EndpointAllowlist.Parse(["192.0.2.1:443"]),
            new ServiceAllowlist(["api.example.test"], (_, _) => Task.FromResult(new[] { IPAddress.Loopback })));

        var unlisted = await SendAsync(proxy.ProxyUri, "CONNECT other.example.test:443 HTTP/1.1\r\n\r\n");
        var plainHttp = await SendAsync(proxy.ProxyUri, "GET http://api.example.test:443/ HTTP/1.1\r\nHost: x\r\n\r\n");
        var otherPort = await SendAsync(proxy.ProxyUri, "CONNECT api.example.test:80 HTTP/1.1\r\n\r\n");
        var refused = await SendAsync(privateOnly.ProxyUri, "CONNECT api.example.test:443 HTTP/1.1\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 403", unlisted);
        Assert.StartsWith("HTTP/1.1 403", plainHttp);
        Assert.StartsWith("HTTP/1.1 403", otherPort);
        Assert.StartsWith("HTTP/1.1 403", refused);
        Assert.Equal(
            [new ProxyDecision("CONNECT", "other.example.test", 443, false, "hostname-not-supported"),
             new ProxyDecision("GET", "api.example.test", 443, false, "hostname-not-supported"),
             new ProxyDecision("CONNECT", "api.example.test", 80, false, "hostname-not-supported")],
            proxy.Decisions.ToArray());
        Assert.Equal([new ProxyDecision("CONNECT", "api.example.test", 443, false, "service-resolution-refused")],
            privateOnly.Decisions.ToArray());
    }

    [Fact]
    public async Task Proxy_ConnectsAllowedServiceHostToTheResolvedAddress()
    {
        // Loopback stands in for the public service address, which the default filter would refuse.
        var services = new ServiceAllowlist(["api.example.test"],
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("::1"), IPAddress.Loopback }), _ => true);
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse(["192.0.2.1:443"]), services);
        using var upstream = new TcpListener(IPAddress.Loopback, ServiceAllowlist.Port);
        bool listening = true;
        try { upstream.Start(); }
        catch (SocketException) { listening = false; }

        var response = await SendAsync(proxy.ProxyUri, "CONNECT api.example.test:443 HTTP/1.1\r\n\r\n");

        Assert.Equal([new ProxyDecision("CONNECT", "api.example.test", 443, true, "service-allowlisted", "127.0.0.1")],
            proxy.Decisions.ToArray());
        if (listening)
        {
            Assert.StartsWith("HTTP/1.1 200 Connection Established", response);
            using var accepted = await upstream.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}

public sealed class ServiceAllowlistTests
{
    [Theory]
    [InlineData("*.githubcopilot.com")]
    [InlineData("API.github.com")]
    [InlineData("api.github.com:443")]
    [InlineData("api.github.com.")]
    [InlineData("203.0.113.7")]
    [InlineData("localhost")]
    [InlineData("-api.github.com")]
    public void Constructor_RejectsInexactHosts(string host)
    {
        Assert.Throws<FormatException>(() => new ServiceAllowlist([host]));
    }

    [Fact]
    public void Contains_MatchesExactHostOnPort443Only()
    {
        var services = new ServiceAllowlist(["api.github.com"]);

        Assert.True(services.Contains("api.github.com", 443));
        Assert.False(services.Contains("api.github.com", 80));
        Assert.False(services.Contains("evil.api.github.com", 443));
        Assert.False(services.Contains("API.GITHUB.COM", 443));
    }

    [Theory]
    [InlineData("140.82.112.6", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void IsPublicIpv4_RefusesNonPublicAndIpv6(string address, bool expected)
    {
        Assert.Equal(expected, ServiceAllowlist.IsPublicIpv4(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task ResolveAsync_ReturnsFirstPublicIpv4OrReason()
    {
        var mixed = new ServiceAllowlist(["api.github.com"], (_, _) => Task.FromResult(new[]
        {
            IPAddress.Parse("2606:4700:4700::1111"), IPAddress.Parse("10.0.0.1"), IPAddress.Parse("140.82.112.6")
        }));
        var privateOnly = new ServiceAllowlist(["api.github.com"],
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("169.254.169.254") }));
        var failing = new ServiceAllowlist(["api.github.com"],
            (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)));

        Assert.Equal((IPAddress.Parse("140.82.112.6"), "service-allowlisted"),
            await mixed.ResolveAsync("api.github.com", CancellationToken.None));
        Assert.Equal(((IPAddress?)null, "service-resolution-refused"),
            await privateOnly.ResolveAsync("api.github.com", CancellationToken.None));
        Assert.Equal(((IPAddress?)null, "service-resolution-failed"),
            await failing.ResolveAsync("api.github.com", CancellationToken.None));
    }
}

/// <summary>Proves the allowlist at the MXC WSLc boundary without credentials or inference.</summary>
public sealed class WslcAllowlistTests(ITestOutputHelper output)
{
    private const string Image = "alpine:3.22";

    [WslcFact]
    public async Task WslcWorkloads_ReachOnlyAllowlistedEndpointsThroughTheProxy()
    {
        Assert.Null(TaskNetworkPolicy.GetUnsupportedReason());
        output.WriteLine($"Windows {Environment.OSVersion.Version}; MXC native {MxcPlatform.NativeVersion}");

        var hostAddress = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var allowed = new TcpListener(hostAddress, 0);
        using var denied = new TcpListener(hostAddress, 0);
        allowed.Start();
        denied.Start();
        int allowedPort = ((IPEndPoint)allowed.LocalEndpoint).Port, deniedPort = ((IPEndPoint)denied.LocalEndpoint).Port;
        using var stopServers = new CancellationTokenSource();
        int allowedHits = 0, deniedHits = 0;
        var servers = Task.WhenAll(
            ServeAsync(allowed, () => Interlocked.Increment(ref allowedHits), stopServers.Token),
            ServeAsync(denied, () => Interlocked.Increment(ref deniedHits), stopServers.Token));
        await using var proxy = new AllowlistProxy(EndpointAllowlist.Parse([$"{hostAddress}:{allowedPort}"]));

        string storage = Directory.CreateTempSubdirectory("cm-mxc-allowlist-").FullName;
        try
        {
            // Setup, outside the proof: warm the image cache so no proof workload can trigger a host pull.
            var warm = await RunAsync(storage, "/bin/true",
                new NetworkPolicy { Egress = new NetworkEgressPolicy { Default = NetworkAction.Allow } });
            Assert.Equal(0, warm.ExitCode);

            string allowedUrl = $"http://{hostAddress}:{allowedPort}", deniedUrl = $"http://{hostAddress}:{deniedPort}";
            var task = await RunRoleAsync(storage, proxy, $"""
                wget -T 5 -qO- {allowedUrl}/task; echo task_allowed=$?
                wget -T 5 -qO- {deniedUrl}/task; echo task_denied=$?
                wget -T 5 -qO- http://allowed.example:{allowedPort}/task; echo task_hostname=$?
                wget -T 5 -qO- "http://[2001:db8::1]:{allowedPort}/task"; echo task_ipv6=$?
                nslookup example.com >/dev/null 2>&1; echo task_dns=$?
                """);
            var tool = await RunRoleAsync(storage, proxy, $"""
                nc -w 5 {hostAddress} {allowedPort} </dev/null; echo tool_direct_allowed=$?
                nc -w 5 {hostAddress} {deniedPort} </dev/null; echo tool_direct_denied=$?
                nc -w 5 1.1.1.1 443 </dev/null; echo tool_direct_public=$?
                nc -w 5 2606:4700:4700::1111 443 </dev/null; echo tool_direct_ipv6=$?
                echo ipv6_addresses=$(grep -vc ' lo$' /proc/net/if_inet6)
                echo default_routes=$(awk 'NR>1 && $2=="00000000"' /proc/net/route | wc -l)
                """);
            var mcp = await RunRoleAsync(storage, proxy, $$"""
                p=${http_proxy#http://}; p=${p%/}
                body='{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
                printf "POST {{allowedUrl}}/mcp HTTP/1.1\r\nHost: mcp\r\nContent-Type: application/json\r\nContent-Length: ${#body}\r\nConnection: close\r\n\r\n$body" | nc -w 5 ${p%:*} ${p##*:} | head -n 1 | grep -q "200 OK"; echo mcp_allowed=$?
                printf "POST {{deniedUrl}}/mcp HTTP/1.1\r\nHost: mcp\r\nContent-Type: application/json\r\nContent-Length: ${#body}\r\nConnection: close\r\n\r\n$body" | nc -w 5 ${p%:*} ${p##*:} | head -n 1 | grep -q "403 Forbidden"; echo mcp_denied_by_proxy=$?
                """);
            var cacheMiss = await Assert.ThrowsAsync<MxcException>(() => RunAsync(storage, "/bin/true",
                TaskNetworkPolicy.Allowlisted(proxy.ProxyUri), "busybox:1.37"));

            foreach (var result in new[] { task, tool, mcp })
                output.WriteLine($"exit={result.ExitCode}\n{result.Stdout}\n{result.Stderr}");
            output.WriteLine(string.Join('\n', proxy.Decisions));

            Assert.Contains("OKtask_allowed=0", task.Stdout);
            Assert.Contains("task_denied=1", task.Stdout);
            Assert.Contains("task_hostname=1", task.Stdout);
            Assert.Contains("task_ipv6=1", task.Stdout);
            Assert.Contains("task_dns=1", task.Stdout);
            Assert.Contains("tool_direct_allowed=1", tool.Stdout);
            Assert.Contains("tool_direct_denied=1", tool.Stdout);
            Assert.Contains("tool_direct_public=1", tool.Stdout);
            Assert.Contains("tool_direct_ipv6=1", tool.Stdout);
            Assert.Contains("ipv6_addresses=0", tool.Stdout);
            Assert.Contains("default_routes=0", tool.Stdout);
            Assert.Contains("mcp_allowed=0", mcp.Stdout);
            Assert.Contains("mcp_denied_by_proxy=0", mcp.Stdout);
            Assert.Contains("not cached", cacheMiss.Message);
            Assert.Equal(2, allowedHits);
            Assert.Equal(0, deniedHits);
            Assert.Equal(2, proxy.Decisions.Count(d => d.Method == "POST"));
            Assert.Contains(proxy.Decisions, d => d.Host == "allowed.example" && d.Reason == "hostname-not-supported");
            Assert.Contains(proxy.Decisions, d => d.Host == "[2001:db8::1]" && d.Reason == "ipv6-not-supported");
        }
        finally
        {
            stopServers.Cancel();
            await servers;
            Directory.Delete(storage, recursive: true);
        }
    }

    private static Task<ExecutionResult> RunRoleAsync(string storage, AllowlistProxy proxy, string script) =>
        RunAsync(storage, $"/bin/sh -c '{script.Replace("'", "'\\''")}'", TaskNetworkPolicy.Allowlisted(proxy.ProxyUri));

    private static Task<ExecutionResult> RunAsync(string storage, string command, NetworkPolicy network, string image = Image) =>
        MxcContainer.RunAsync(new ContainerRequest(command)
        {
            Containment = new Containment.Wslc { Image = image, StoragePath = storage },
            Network = network,
            TimeoutMs = 180_000,
        });

    private static async Task ServeAsync(TcpListener listener, Action hit, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                hit();
                var stream = client.GetStream();
                await ReadRequestAsync(stream, token);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), token);
            }
            catch (OperationCanceledException) { return; }
            catch (IOException) { }
        }
    }

    /// <summary>Reads the complete request so closing the socket cannot reset the response.</summary>
    private static async Task ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var received = new List<byte>();
        var buffer = new byte[4096];
        int headerEnd;
        while ((headerEnd = received.ToArray().AsSpan().IndexOf("\r\n\r\n"u8)) < 0)
        {
            int read = await stream.ReadAsync(buffer, token);
            if (read == 0)
                return;
            received.AddRange(buffer.AsSpan(0, read));
        }
        var head = Encoding.Latin1.GetString(received.ToArray(), 0, headerEnd);
        var length = head.Split("\r\n").Select(l => l.Split(':', 2))
            .Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(p => int.Parse(p[1].Trim())).FirstOrDefault();
        while (received.Count < headerEnd + 4 + length)
        {
            int read = await stream.ReadAsync(buffer, token);
            if (read == 0)
                return;
            received.AddRange(buffer.AsSpan(0, read));
        }
    }
}
