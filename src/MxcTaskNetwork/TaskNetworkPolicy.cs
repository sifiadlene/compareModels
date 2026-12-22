using Microsoft.Mxc.Sdk.V1;

namespace MxcTaskNetwork;

/// <summary>Builds and gates the MXC WSLc policy for an allowlisted Task network.</summary>
public static class TaskNetworkPolicy
{
    /// <summary>
    /// Denies all direct egress, ingress, and host loopback. MXC relays the workload only to the
    /// app-owned proxy and refuses DNS, so every destination decision is made by <see cref="AllowlistProxy"/>.
    /// </summary>
    public static NetworkPolicy Allowlisted(Uri proxyUri) => new()
    {
        Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny },
        Ingress = new NetworkIngressPolicy { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny },
        RuntimeConfig = new NetworkRuntimeConfig { NetworkProxy = proxyUri.GetLeftPart(UriPartial.Authority) },
    };

    /// <summary>Returns null when the host can enforce the allowlist; otherwise the reason the Run is blocked.</summary>
    public static string? GetUnsupportedReason()
    {
        if (MxcPlatform.NativeVersion != "1.3.0")
            return $"MXC native version '{MxcPlatform.NativeVersion}' has not been proven; expected 1.3.0.";
        var support = MxcPlatform.GetPlatformSupport();
        if (!support.IsSupported || !support.AvailableMethods.Contains(ContainmentBackend.Wslc))
            return $"MXC WSLc is unavailable: {support.Reason ?? "backend not reported"}.";
        return null;
    }
}
