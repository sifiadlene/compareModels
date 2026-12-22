using System.Net;
using System.Net.Sockets;

namespace MxcTaskNetwork;

public sealed record AllowlistDecision(bool Allowed, string Reason);

/// <summary>
/// Task endpoint allowlist of IPv4 CIDR and TCP port entries, such as <c>203.0.113.0/24:443</c>.
/// Hostnames and IPv6 are rejected because DNS answers and IPv6 cannot be proven at the WSLc boundary.
/// </summary>
public sealed class EndpointAllowlist
{
    private readonly IReadOnlyList<(uint Network, uint Mask, int Port)> _entries;

    private EndpointAllowlist(IReadOnlyList<(uint, uint, int)> entries) => _entries = entries;

    public static EndpointAllowlist Parse(IEnumerable<string> entries)
    {
        var parsed = new List<(uint, uint, int)>();
        foreach (var entry in entries)
        {
            var colon = entry.LastIndexOf(':');
            if (colon < 0 || !int.TryParse(entry[(colon + 1)..], out var port) || port is < 1 or > 65535)
                throw new FormatException($"Allowlist entry '{entry}' must be IPv4-CIDR:port.");

            var cidr = entry[..colon];
            var slash = cidr.IndexOf('/');
            var address = slash < 0 ? cidr : cidr[..slash];
            var prefix = 32;
            if (!TryParseIpv4(address, out var network)
                || (slash >= 0 && (!int.TryParse(cidr[(slash + 1)..], out prefix) || prefix is < 0 or > 32)))
                throw new FormatException($"Allowlist entry '{entry}' must use an IPv4 address or CIDR; hostnames and IPv6 are not supported.");

            var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
            parsed.Add((network & mask, mask, port));
        }

        if (parsed.Count == 0)
            throw new FormatException("An allowlisted Task network requires at least one endpoint.");
        return new EndpointAllowlist(parsed);
    }

    public AllowlistDecision Evaluate(string host, int port)
    {
        host = host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            return new(false, "ipv6-not-supported");
        if (!TryParseIpv4(host, out var address))
            return new(false, "hostname-not-supported");
        foreach (var (network, mask, allowedPort) in _entries)
        {
            if ((address & mask) == network && port == allowedPort)
                return new(true, "allowlisted");
        }
        return new(false, "not-allowlisted");
    }

    private static bool TryParseIpv4(string text, out uint value)
    {
        value = 0;
        var parts = text.Split('.');
        if (parts.Length != 4)
            return false;
        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3 || !part.All(char.IsAsciiDigit) || (part.Length > 1 && part[0] == '0'))
                return false;
            var octet = int.Parse(part);
            if (octet > 255)
                return false;
            value = (value << 8) | (uint)octet;
        }
        return true;
    }
}
