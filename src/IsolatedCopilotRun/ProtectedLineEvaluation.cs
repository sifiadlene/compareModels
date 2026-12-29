using System.Diagnostics;
using ComparisonCore;

namespace IsolatedCopilotRun;

internal static class ProtectedLineEvaluation
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);
    private const string RunScript = """
        import os, runpy, sys
        script = sys.argv[1]
        sys.argv[:] = [script]
        sys.path.insert(0, os.path.dirname(script))
        runpy.run_path(script, run_name="__main__")
        """;

    internal const string Command = "python-line";

    public static void Validate(AcceptanceCheck check)
    {
        if (check.Command != Command || check.Arguments.IsDefaultOrEmpty || check.Arguments.Length != 2
            || !ComparisonSnapshot.SupportsPath(check.Arguments[0])
            || !check.Arguments[0].EndsWith(".py", StringComparison.Ordinal)
            || check.Arguments[1].Length > 4096 || check.Arguments[1].Any(char.IsControl))
        {
            throw new ComparisonBlockedException(
                "Use python-line with two arguments: a tracked relative .py path and one expected output line.");
        }
    }

    public static async Task<CommandReport> EvaluateAsync(PreparedImage image, ComparisonSnapshot snapshot, string identity,
        AcceptanceCheck check, CancellationToken cancellationToken, bool baseline = false)
    {
        Validate(check);
        if (!StringComparer.Ordinal.Equals(snapshot.GetIdentity(), identity))
        {
            return new(check.Id, null, Diagnostic: "The Evaluation snapshot identity does not match.");
        }
        string script = check.Arguments[0];
        if (!snapshot.Contains(script))
        {
            return new(check.Id, 1, Diagnostic: "The candidate does not contain the checked script.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long started = Stopwatch.GetTimestamp();
        deadline.CancelAfter(Timeout);
        var token = deadline.Token;
        var ledger = new RunLedger($"cm5-comparison-{Guid.NewGuid():N}", "Protected Comparison Evaluation");
        bool scriptStarted = false;
        try
        {
            using var evaluator = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token,
                workspaceOwner: "0:0", ledger: ledger, role: "comparison-evaluation");
            await IsolationChecks.VerifyExecutorAsync(evaluator, token);
            if (!await VerifyDeniedNetworkAsync(evaluator, token))
            {
                return new(check.Id, null, Diagnostic: "The Evaluation network boundary could not be verified.");
            }
            await evaluator.SeedArchiveAsync(snapshot.ToArchive(), token, asWorkload: false);
            var staged = await ComparisonSnapshot.FromArchiveAsync(await evaluator.CaptureAsync(token), token);
            if (!StringComparer.Ordinal.Equals(staged.GetIdentity(), identity))
            {
                return new(check.Id, null, Diagnostic: "The staged Evaluation project did not match its frozen identity.");
            }

            var ready = await RunPythonAsync(evaluator, TimeSpan.FromSeconds(5), token, "-c", "print('comparison-ready')");
            if (ready is not { Status: "completed", ExitCode: 0, Output: "comparison-ready\n" })
            {
                return new(check.Id, null, Diagnostic: "The protected Python launcher did not initialize.");
            }

            // Leave time for the guest to report its deadline and terminate descendants before the host cancels the role;
            // under load, WSLc exec round trips can take several seconds.
            var remaining = Timeout - Stopwatch.GetElapsedTime(started) - TimeSpan.FromSeconds(15);
            if (remaining < TimeSpan.FromSeconds(1))
            {
                return new(check.Id, null, Diagnostic: "Protected Evaluation exceeded its setup deadline.");
            }
            scriptStarted = true;
            var result = await RunPythonAsync(evaluator, remaining, token, "-c", RunScript, "/workspace/" + script);
            if (result.Status != "completed")
            {
                return new(check.Id, baseline ? null : 1, Diagnostic: result.Status == "timeout"
                    ? "The acceptance command timed out." : "The acceptance command did not produce bounded output.");
            }
            bool passed = result.ExitCode == 0 && result.Output == check.Arguments[1] + "\n";
            return new(check.Id, passed ? 0 : 1, Diagnostic: passed ? null : "The script did not exit successfully with the expected line.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(check.Id, !baseline && scriptStarted ? 1 : null, Diagnostic: "Protected Evaluation exceeded its deadline.");
        }
        finally
        {
            if (!ledger.Close())
            {
                throw new RunInfrastructureException(
                    "Protected Evaluation release was not verified. Resolve the app's outstanding role ledger.", CleanupStatus.Unverified);
            }
        }
    }

    /// <summary>Confirms from inside the role that it has no default route and only loopback IPv6.</summary>
    internal static async Task<bool> VerifyDeniedNetworkAsync(MxcExecutor role, CancellationToken token) =>
        (await role.WorkloadProbeAsync(
            "awk 'NR > 1 && $2 == \"00000000\" {exit 1}' /proc/net/route && " +
            "awk '$NF != \"lo\" {exit 1}' /proc/net/if_inet6", token)).ExitCode == 0;

    private static async Task<ExecutorProcessResult> RunPythonAsync(MxcExecutor evaluator, TimeSpan timeout, CancellationToken token,
        params string[] arguments)
    {
        try
        {
            return await evaluator.RunToolAsync(
                ["/opt/sandbox/confine-workspace", "bash", "/usr/bin/python3", "-I", "-B", .. arguments],
                null, timeout, token);
        }
        finally
        {
            await evaluator.KillWorkloadAsync();
        }
    }
}
