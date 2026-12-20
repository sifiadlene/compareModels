using System.Net;
using System.Text.Json;
using Microsoft.WSL.Containers;
using WslContainerFeasibility;

namespace IsolatedCopilotRun;

internal static class IsolationChecks
{
    internal const string AgentDrop = "/opt/copilot/drop-workload";
    internal const string ExecutorDrop = "/opt/sandbox/drop-workload";

    internal static async Task<string> VerifyRolePrivilegeAsync(
        Container container, JsonElement root, string sessionName, PreparedImage image, ContainerNetworkingMode? network,
        string drop, CancellationToken cancellationToken)
    {
        var host = root.GetProperty("HostConfig");
        Require(host.GetProperty("CapDrop").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["ALL"]),
            "CapDrop is not exactly ALL.");
        var added = host.GetProperty("CapAdd").EnumerateArray()
            .Select(value => value.GetString()!.Replace("CAP_", "", StringComparison.Ordinal)).Order().ToArray();
        Require(added.SequenceEqual(Wsl.Capabilities.Order()), $"CapAdd is {string.Join(',', added)}.");
        Require(!host.TryGetProperty("Privileged", out var privileged) || privileged.ValueKind == JsonValueKind.False,
            "Inspect() reports a privileged container.");
        if (root.GetProperty("Config").TryGetProperty("Entrypoint", out var entrypoint)
            && entrypoint.ValueKind == JsonValueKind.Array)
        {
            Require(!entrypoint.EnumerateArray().Any(), "The image defines an ENTRYPOINT.");
        }

        Require(root.GetProperty("Image").GetString() == image.ImageId, "Container image ID does not match the built image.");
        if (network is { } mode)
        {
            Require(string.Equals(host.GetProperty("NetworkMode").GetString(), mode == ContainerNetworkingMode.Bridged ? "bridge" : "none",
                StringComparison.OrdinalIgnoreCase), $"Unexpected network mode {host.GetProperty("NetworkMode").GetString()}.");
        }

        string id = root.GetProperty("Id").GetString()!;
        string daemon = (await RunImages.WslcAsync(cancellationToken, "--session", sessionName, "system", "session", "run",
            "docker", "inspect", "--format", "{{.HostConfig.Privileged}}", id)).Trim();
        Require(daemon == "false", $"Daemon reports Privileged={daemon}.");
        string checkState = drop[..drop.LastIndexOf('/')] + "/check-state";
        var workload = await Wsl.ProbeAsync(container, [drop, "/bin/sh", checkState], cancellationToken);
        Require(workload.ExitCode == 0 && workload.Output.Contains("STATE_OK"), $"Workload state check failed: {workload.Output.Trim()}");
        var asRoot = await Wsl.ProbeAsync(container, ["/bin/sh", checkState], cancellationToken);
        Require(asRoot.ExitCode != 0 && !asRoot.Output.Contains("STATE_OK"), "Negative control: check-state passed as root.");
        return $"CapDrop=ALL CapAdd={string.Join(',', added)} privileged=false(daemon) image={image.ImageId[..19]} " +
               $"{workload.Output.Split('\n')[0].Trim()}; root control rejected";
    }

    internal static async Task<string> VerifyRuntimePrivilegeAsync(
        Container agentContainer, string executable, CancellationToken cancellationToken)
    {
        var result = await Wsl.ProbeAsync(agentContainer, ["/bin/sh", "-c",
            "for d in /proc/[0-9]*; do if { tr '\\0' ' ' < \"$d/cmdline\"; } 2>/dev/null " +
            "| awk -v prefix=\"$1 \" 'index($0, prefix) == 1 {found=1} END {exit !found}'; then " +
            "awk '/^Uid:/{u=$2} /^CapEff:/{c=$2} /^CapBnd:/{b=$2} /^NoNewPrivs:/{n=$2} END{print u, c, b, n}' \"$d/status\" || exit; fi; done",
            "sh", executable],
            cancellationToken);
        string[] lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Require(result.ExitCode == 0 && lines.Length >= 1, "The runtime process state was not available.");
        Require(lines.All(line => line == "1000 0000000000000000 0000000000000000 1"),
            $"Runtime process state is not workload/no-caps/no-new-privs: {string.Join(" | ", lines)}");
        return $"{lines.Length} runtime process(es): uid=1000 CapEff=0 CapBnd=0 NoNewPrivs=1";
    }

    internal static async Task<string> VerifyProcessVisibilityAsync(
        Container agentContainer, Container executorContainer, string executable, CancellationToken cancellationToken)
    {
        const string commandLineScan =
            "for f in /proc/[0-9]*/cmdline; do { tr '\\0' ' ' < \"$f\"; } 2>/dev/null; echo; done " +
            "| awk -v prefix=\"$1\" 'index($0, prefix) == 1 {n++} END {print n+0}'";
        string prefix = executable + " ";
        var agent = await Wsl.WorkloadProbeAsync(agentContainer, AgentDrop, commandLineScan, cancellationToken, prefix);
        var executor = await Wsl.WorkloadProbeAsync(executorContainer, ExecutorDrop, commandLineScan, cancellationToken, prefix);
        Require(agent.ExitCode == 0 && int.TryParse(agent.Output.Trim(), out int seen) && seen >= 1,
            "Positive control: the agent cannot see its runtime process.");
        Require(executor.ExitCode == 0 && executor.Output.Trim() == "0",
            "Process visibility: runtime absence in the executor was not verified.");
        return "agent sees its runtime; executor sees 0 runtime processes";
    }

    internal static async Task<string> VerifyExecutorNetworkingAsync(
        Container blockedExecutor, Container bridgedExecutor, CancellationToken cancellationToken)
    {
        const string networkProbe =
            "ip=\"$2\"; [ -n \"$ip\" ] || ip=$(getent hosts host.wslc.internal | awk '$1 ~ /^[0-9.]+$/ {print $1; exit}'); " +
            "echo \"IP=$ip\"; timeout 5 bash -c 'exec 3<>/dev/tcp/$0/$1 && printf \"GET / HTTP/1.0\\r\\n\\r\\n\" >&3 && cat <&3' \"$ip\" \"$1\" " +
            "| grep -q OK && echo REACHED || echo BLOCKED";
        using var endpoint = new LoopbackEndpoint();
        string blockedMode = Wsl.Inspect(blockedExecutor).GetProperty("HostConfig").GetProperty("NetworkMode").GetString() ?? "";
        string bridgedMode = Wsl.Inspect(bridgedExecutor).GetProperty("HostConfig").GetProperty("NetworkMode").GetString() ?? "";
        Require(blockedMode == "none", $"Blocked Task executor network mode is '{blockedMode}'.");
        Require(bridgedMode == "bridge", $"Unrestricted positive-control network mode is '{bridgedMode}'.");
        var positiveRequest = endpoint.WaitForRequestAsync(TimeSpan.FromSeconds(15));
        var positive = await Wsl.WorkloadProbeAsync(bridgedExecutor, ExecutorDrop, networkProbe,
            cancellationToken, endpoint.Port.ToString(), "");
        bool accepted = await positiveRequest;
        Require(positive.ExitCode == 0 && positive.Output.Contains("REACHED") && accepted,
            $"Positive control: a bridged container could not reach the host endpoint (accepted={accepted}, {positive.Output.Trim()}).");
        string address = positive.Output.Split('\n').First(line => line.StartsWith("IP=", StringComparison.Ordinal))[3..].Trim();
        Require(IPAddress.TryParse(address, out _), "The bridged control reported no host address.");
        var blockedRequest = endpoint.WaitForRequestAsync(TimeSpan.FromSeconds(8));
        var blocked = await Wsl.WorkloadProbeAsync(blockedExecutor, ExecutorDrop, networkProbe,
            cancellationToken, endpoint.Port.ToString(), address);
        bool reached = await blockedRequest;
        Require(blocked.ExitCode == 0 && blocked.Output.Contains("BLOCKED") && !reached, "The executor's network block was not verified.");
        return $"explicit unrestricted control (bridge) reached {address}:{endpoint.Port}; blocked executor (none) could not";
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
