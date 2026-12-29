using ComparisonCore;

namespace IsolatedCopilotRun;

internal static class ProtectedLineEvaluation
{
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
        AcceptanceCheck check, CancellationToken cancellationToken)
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
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var ledger = new RunLedger($"cm5-comparison-{Guid.NewGuid():N}", "Protected Comparison Evaluation");
        try
        {
            using var evaluator = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token,
                workspaceOwner: "0:0", ledger: ledger, role: "comparison-evaluation");
            await IsolationChecks.VerifyExecutorAsync(evaluator, token);
            var network = await evaluator.WorkloadProbeAsync(
                "awk 'NR > 1 && $2 == \"00000000\" {exit 1}' /proc/net/route && " +
                "awk '$NF != \"lo\" {exit 1}' /proc/net/if_inet6", token);
            if (network.ExitCode != 0)
            {
                return new(check.Id, null, Diagnostic: "The Evaluation network boundary could not be verified.");
            }
            await evaluator.SeedArchiveAsync(snapshot.ToArchive(), token, asWorkload: false);
            var staged = await ComparisonSnapshot.FromArchiveAsync(await evaluator.CaptureAsync(token), token);
            if (!StringComparer.Ordinal.Equals(staged.GetIdentity(), identity))
            {
                return new(check.Id, null, Diagnostic: "The staged Evaluation project did not match its frozen identity.");
            }

            var ready = await RunPythonAsync(evaluator, token, "-c", "print('comparison-ready')");
            if (ready is not { Status: "completed", ExitCode: 0, Output: "comparison-ready\n" })
            {
                return new(check.Id, null, Diagnostic: "The protected Python launcher did not initialize.");
            }

            var result = await RunPythonAsync(evaluator, token, "/workspace/" + script);
            if (result.Status != "completed")
            {
                return new(check.Id, null, Diagnostic: result.Status == "timeout"
                    ? "The acceptance command timed out." : "The acceptance command did not produce bounded output.");
            }
            bool passed = result.ExitCode == 0 && result.Output == check.Arguments[1] + "\n";
            return new(check.Id, passed ? 0 : 1, Diagnostic: passed ? null : "The script did not exit successfully with the expected line.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(check.Id, null, Diagnostic: "Protected Evaluation exceeded its deadline.");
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

    private static async Task<ExecutorProcessResult> RunPythonAsync(MxcExecutor evaluator, CancellationToken token,
        params string[] arguments)
    {
        try
        {
            return await evaluator.RunToolAsync(
                ["/opt/sandbox/confine-workspace", "bash", "/usr/bin/python3", "-I", "-B", .. arguments],
                null, TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            await evaluator.KillWorkloadAsync();
        }
    }
}
