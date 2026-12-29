using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MxcTaskNetwork;

/// <summary>
/// Proxy decision record. It never includes headers, bodies, or credentials. <paramref name="ResolvedAddress"/>
/// is the host-side answer used for a service hostname, when one was resolved.
/// </summary>
public sealed record ProxyDecision(string Method, string Host, int Port, bool Allowed, string Reason, string? ResolvedAddress = null);

/// <summary>
/// App-owned HTTP forward proxy on host loopback. MXC relays the denied-egress WSLc workload only to
/// this proxy, which connects to IPv4 endpoints on the allowlist, tunnels <c>CONNECT</c> to optional
/// service hostnames resolved on the host, and refuses everything else.
/// </summary>
public sealed class AllowlistProxy : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxConnections = 64;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<Task, byte> _handlers = new();
    private readonly EndpointAllowlist _allowlist;
    private readonly ServiceAllowlist? _services;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;

    public AllowlistProxy(EndpointAllowlist allowlist, ServiceAllowlist? services = null)
    {
        _allowlist = allowlist;
        _services = services;
        _listener.Start();
        _acceptLoop = AcceptLoopAsync();
    }

    public Uri ProxyUri => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");

    public ConcurrentQueue<ProxyDecision> Decisions { get; } = new();

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            if (_handlers.Count >= MaxConnections)
            {
                client.Dispose();
                continue;
            }
            var handler = HandleAsync(client);
            _handlers.TryAdd(handler, 0);
            _ = handler.ContinueWith(t => _handlers.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        var downstream = client.GetStream();
        try
        {
            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            headerTimeout.CancelAfter(HeaderTimeout);
            var read = await ReadHeadAsync(downstream, headerTimeout.Token);
            if (read is not var (head, rest))
                return;

            var requestLine = head[..head.IndexOf("\r\n", StringComparison.Ordinal)];
            var parts = requestLine.Split(' ');
            if (parts.Length != 3 || !TryGetTarget(parts[0], parts[1], out var host, out var port, out var originForm))
            {
                Decisions.Enqueue(new(parts[0], "", 0, false, "malformed-request"));
                await RespondAsync(downstream, "400 Bad Request");
                return;
            }

            IPAddress? target = null;
            string reason;
            if (parts[0] == "CONNECT" && _services?.Contains(host, port) == true)
            {
                (target, reason) = await _services.ResolveAsync(host, _stop.Token);
                Decisions.Enqueue(new(parts[0], host, port, target is not null, reason, target?.ToString()));
            }
            else
            {
                var decision = _allowlist.Evaluate(host, port);
                reason = decision.Reason;
                if (decision.Allowed)
                    target = IPAddress.Parse(host);
                Decisions.Enqueue(new(parts[0], host, port, decision.Allowed, reason));
            }
            if (target is null)
            {
                await RespondAsync(downstream, "403 Forbidden");
                return;
            }

            using var upstreamClient = new TcpClient(AddressFamily.InterNetwork);
            await upstreamClient.ConnectAsync(target, port, _stop.Token);
            var upstream = upstreamClient.GetStream();
            if (parts[0] == "CONNECT")
            {
                await downstream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), _stop.Token);
            }
            else
            {
                var forwarded = $"{parts[0]} {originForm} {parts[2]}{head[requestLine.Length..]}";
                await upstream.WriteAsync(Encoding.Latin1.GetBytes(forwarded), _stop.Token);
            }
            await upstream.WriteAsync(rest, _stop.Token);

            await Task.WhenAll(
                PumpAsync(downstream, upstream, upstreamClient.Client, _stop.Token),
                PumpAsync(upstream, downstream, client.Client, _stop.Token));
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (IOException) { }
        catch (SocketException)
        {
            await TryRespondAsync(downstream, "502 Bad Gateway");
        }
    }

    /// <summary>Copies one direction, then half-closes the destination so the other direction can finish.</summary>
    private static async Task PumpAsync(NetworkStream source, NetworkStream destination, Socket destinationSocket, CancellationToken token)
    {
        try
        {
            await source.CopyToAsync(destination, token);
            destinationSocket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            destinationSocket.Close();
        }
    }

    private static bool TryGetTarget(string method, string target, out string host, out int port, out string originForm)
    {
        host = "";
        port = 0;
        originForm = "";
        if (method == "CONNECT")
        {
            var colon = target.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(target[(colon + 1)..], out port))
                return false;
            host = target[..colon];
            return true;
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp)
            return false;
        host = uri.Host;
        port = uri.Port;
        originForm = uri.PathAndQuery;
        return true;
    }

    private static async Task<(string Head, byte[] Body)?> ReadHeadAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), token);
            if (read == 0)
                return null;
            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return (Encoding.Latin1.GetString(buffer, 0, end + 4), buffer[(end + 4)..length]);
        }
        return null;
    }

    private static Task RespondAsync(NetworkStream stream, string status) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")).AsTask();

    private static async Task TryRespondAsync(NetworkStream stream, string status)
    {
        try { await RespondAsync(stream, status); } catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _acceptLoop;
        await Task.WhenAll(_handlers.Keys);
        _stop.Dispose();
    }
}
