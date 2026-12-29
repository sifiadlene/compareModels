using System.Net;
using System.Net.Sockets;

namespace MxcTaskNetwork;

/// <summary>
/// Agent-only Copilot service destinations: exact hostnames on TCP 443, reachable only through <c>CONNECT</c>.
/// The proxy resolves each name on the host and connects only to a public IPv4 answer, so the workload never
/// uses DNS and a name cannot be pointed at a private, loopback, or link-local address. This is separate from
/// <see cref="EndpointAllowlist"/>, which governs Task endpoints and still rejects hostnames.
/// </summary>
public sealed class ServiceAllowlist
{
    public const int Port = 443;
    private readonly HashSet<string> _hosts;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IPAddress, bool> _isPermitted;

    public ServiceAllowlist(
        IEnumerable<string> hosts,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IPAddress, bool>? isPermittedAddress = null)
    {
        _hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in hosts)
        {
            if (!IsExactHostname(host))
                throw new FormatException($"Service host '{host}' must be an exact lowercase DNS name without wildcards or a port.");
            _hosts.Add(host);
        }
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _isPermitted = isPermittedAddress ?? IsPublicIpv4;
    }

    public IReadOnlyCollection<string> Hosts => _hosts;

    public bool Contains(string host, int port) => port == Port && _hosts.Contains(host);

    /// <summary>Returns the first permitted IPv4 answer, or null with the reason the destination is refused.</summary>
    public async Task<(IPAddress? Address, string Reason)> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        IPAddress[] answers;
        try { answers = await _resolve(host, cancellationToken); }
        catch (SocketException) { return (null, "service-resolution-failed"); }
        var address = answers.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && _isPermitted(a));
        return address is null ? (null, "service-resolution-refused") : (address, "service-allowlisted");
    }

    private static bool IsExactHostname(string host) =>
        host.Length is > 0 and <= 253
        && host.Contains('.')
        && !IPAddress.TryParse(host, out _)
        && host.Split('.').All(label => label.Length is > 0 and <= 63
            && label[0] != '-' && label[^1] != '-'
            && label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'));

    /// <summary>False for unspecified, private, shared, loopback, link-local, documentation, benchmark, multicast and reserved IPv4.</summary>
    public static bool IsPublicIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = address.GetAddressBytes();
        return !(b[0] is 0 or 10 or 127 or >= 224
            || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 198 && b[1] is 18 or 19)
            || (b[0] == 198 && b[1] == 51 && b[2] == 100)
            || (b[0] == 203 && b[1] == 0 && b[2] == 113));
    }
}
