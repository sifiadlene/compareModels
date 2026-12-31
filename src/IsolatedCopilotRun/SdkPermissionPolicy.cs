using ComparisonCore;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

internal static class SdkPermissionPolicy
{
#pragma warning disable MCPSDK001 // Canonical SDK paths are required for fail-closed authorization.
    internal static (bool Approved, string Kind, string Reason) Decide(
        PermissionRequest request, bool requiresHumanApproval,
        Configuration? configuration = null, CancellationToken stop = default)
    {
        string kind = GetKind(request);
        if (requiresHumanApproval)
        {
            return (false, kind, "human approval required");
        }
        if (stop.IsCancellationRequested)
        {
            return (false, kind, "Run has ended");
        }
        if (configuration is not null)
        {
            if (request is not PermissionRequestCustomTool { ToolName: { } tool, SkipPermission: not true }
                || !SdkRuntimeGate.SessionTools(configuration).Contains(tool))
            {
                return (false, kind, "request is not for a configured host-owned tool");
            }
            if (!configuration.DeniedTools.IsDefault && configuration.DeniedTools.Contains(tool))
            {
                return (false, kind, "tool permission denied by the Configuration");
            }
        }

        return request switch
        {
            PermissionRequestCustomTool { SkipPermission: true } =>
                (false, kind, "custom tool skip permission is forbidden"),
            PermissionRequestCustomTool custom when SdkRuntimeGate.IsHostOwnedToolName(custom.ToolName)
                || configuration is not null && SdkRuntimeGate.SessionTools(configuration).Contains(custom.ToolName) =>
                (true, kind, "host-owned custom tool allowlisted"),
            PermissionRequestCustomTool =>
                (false, kind, "custom tool not allowlisted"),
            PermissionRequestRead read when read.RequestSandboxBypass == true =>
                (false, kind, "sandbox bypass requested"),
            PermissionRequestRead read => CheckPaths(kind, read.Path, read.ResolvedPath),
            PermissionRequestWrite write when write.RequestSandboxBypass == true =>
                (false, kind, "sandbox bypass requested"),
            PermissionRequestWrite write => CheckPaths(kind, write.FileName, write.ResolvedPath),
            _ => (false, kind, "permission kind not allowlisted")
        };
    }
#pragma warning restore MCPSDK001

    private static (bool Approved, string Kind, string Reason) CheckPaths(string kind, string? path, string? resolvedPath)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(resolvedPath))
        {
            return (false, kind, "file path identity missing");
        }

        if (!PermissionPolicy.IsInsideWorkspace(path) || !PermissionPolicy.IsInsideWorkspace(resolvedPath))
        {
            return (false, kind, "file path outside workspace");
        }

        return (true, kind, "workspace file operation allowlisted");
    }

    private static string GetKind(PermissionRequest request) => request switch
    {
        PermissionRequestCustomTool => "custom-tool",
        PermissionRequestRead => "read",
        PermissionRequestWrite => "write",
        PermissionRequestShell => "shell",
        PermissionRequestUrl => "url",
        PermissionRequestMcp => "mcp",
        PermissionRequestMemory => "memory",
        _ => "unknown"
    };
}
