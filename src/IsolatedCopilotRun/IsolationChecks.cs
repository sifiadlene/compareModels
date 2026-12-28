namespace IsolatedCopilotRun;

/// <summary>In-guest isolation probes for MXC roles; nothing is inspected through the WSL container CLI.</summary>
internal static class IsolationChecks
{
    private const string HostShares =
        "awk '{for(i=7;i<=NF;i++) if($i==\"-\"){if($(i+1)==\"virtiofs\"||$(i+1)==\"9p\") n++; break}} END{print n+0}' /proc/self/mountinfo";
    private const string RuntimeState = "1000 0000000000000000 0000000000000000 1";

    /// <summary>Workload identity, a root negative control, and the absence of host shares.</summary>
    internal static async Task<string> VerifyExecutorAsync(MxcExecutor executor, CancellationToken cancellationToken)
    {
        const string checkState = "/bin/sh /opt/sandbox/check-state";
        var workload = await executor.WorkloadProbeAsync(checkState, cancellationToken);
        Require(workload.ExitCode == 0 && workload.Output.Contains("STATE_OK"), $"Workload state check failed: {workload.Output.Trim()}");
        var asRoot = await executor.ProbeAsync(checkState, cancellationToken);
        Require(asRoot.ExitCode != 0 && !asRoot.Output.Contains("STATE_OK"), "Negative control: check-state passed as root.");
        var shares = await executor.ProbeAsync(HostShares, cancellationToken);
        Require(shares.ExitCode == 0 && shares.Output.Trim() == "0", $"Expected no host shares; found {shares.Output.Trim()}.");
        return $"{workload.Output.Split('\n')[0].Trim()}; root control rejected; host shares=0";
    }

    /// <summary>Checks the agent workload's own in-guest report, written before its relay started.</summary>
    internal static (string Privilege, string Runtime) VerifyAgent(string diagnostics)
    {
        string[] lines = diagnostics.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string Value(string key) => lines.LastOrDefault(line => line.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? "";
        string state = Value("agent_state");
        Require(state.Contains("STATE_OK"), $"Agent workload state check failed: {state}");
        Require(Value("agent_root_control") == "rejected", "Negative control: agent check-state passed as root.");
        Require(Value("agent_host_shares") == "0", $"Expected no agent host shares; found {Value("agent_host_shares")}.");
        // The allowlist proxy policy makes MXC bind its gateway resolv.conf read-only; no other host share is allowed.
        Require(Value("agent_gateway_resolv") is "0" or "1", $"Unexpected MXC gateway resolv.conf mounts: {Value("agent_gateway_resolv")}.");
        string[] runtime = lines.Where(line => line.StartsWith("runtime_state=", StringComparison.Ordinal))
            .Select(line => line["runtime_state=".Length..]).ToArray();
        Require(runtime.Length >= 1 && runtime.All(line => line == RuntimeState),
            $"Runtime process state is not workload/no-caps/no-new-privs: {string.Join(" | ", runtime)}");
        Require(int.TryParse(Value("agent_runtime_visible"), out int visible) && visible >= 1,
            "Positive control: the agent workload cannot see its runtime process.");
        return ($"{state}; root control rejected; host shares=0; MXC gateway resolv.conf mounts={Value("agent_gateway_resolv")}",
            $"{runtime.Length} runtime process(es): uid=1000 CapEff=0 CapBnd=0 NoNewPrivs=1");
    }

    /// <summary>The executor's workload cannot see the agent's runtime process.</summary>
    internal static async Task<string> VerifyProcessVisibilityAsync(MxcExecutor executor, CancellationToken cancellationToken)
    {
        var executorView = await executor.WorkloadProbeAsync(
            "for f in /proc/[0-9]*/cmdline; do { tr '\\0' ' ' < \"$f\"; } 2>/dev/null; echo; done " +
            "| awk -v prefix=\"$1\" 'index($0, prefix) == 1 {n++} END {print n+0}'",
            cancellationToken, MxcAgent.RuntimeExecutable + " ");
        Require(executorView.ExitCode == 0 && executorView.Output.Trim() == "0",
            "Process visibility: runtime absence in the executor was not verified.");
        return "agent sees its runtime; executor sees 0 runtime processes";
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
