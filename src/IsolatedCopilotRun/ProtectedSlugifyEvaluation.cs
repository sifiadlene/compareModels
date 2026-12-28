using System.Text.Json;

namespace IsolatedCopilotRun;

/// <summary>Distinguishes check results from incomplete or blocked Evaluations.</summary>
public enum EvaluationOutcome
{
    Passed,
    Failed,
    Unrunnable,
    Blocked,
    InfrastructureFailure,
    TimedOut,
    Cancelled
}

internal sealed record SlugifyCheck(string Name, EvaluationOutcome Outcome);

internal static class ProtectedSlugifyEvaluation
{
    private const int CandidateSizeLimit = 64 * 1024;
    private const string CandidateFile = "slugify.py";
    private const string Adapter = """
        import contextlib, json, os, runpy, sys
        with open(os.devnull, "w") as diagnostics:
            with contextlib.redirect_stdout(diagnostics), contextlib.redirect_stderr(diagnostics):
                value = runpy.run_path("/workspace/slugify.py")["slugify"](sys.argv[1])
        print(json.dumps(value))
        """;

    // Call only after the Task executor has stopped. Only the fixed candidate file crosses the boundary, through stdin;
    // the Evaluation role has no host share and no network.
    internal static async Task<SlugifyCheck[]> EvaluateAsync(
        RunPaths paths, PreparedImage image, CancellationToken cancellationToken, Action? onCleanupVerified = null,
        RunLedger? ledger = null, Func<MxcExecutor, CancellationToken, Task>? inspect = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        string trustedChecks = Path.Combine(AppContext.BaseDirectory, "tasks", "slugify", "checks", "cases.json");
        var cases = JsonSerializer.Deserialize<SlugifyCase[]>(
            await File.ReadAllTextAsync(trustedChecks, token), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("The trusted slugify checks are missing.");
        if (cases.Length == 0 || cases.Any(check => string.IsNullOrEmpty(check.Name) || check.Input is null || check.Expected is null))
        {
            throw new InvalidDataException("The trusted slugify checks are invalid.");
        }

        string candidate = Path.Combine(paths.Workspace, CandidateFile);
        var input = new FileInfo(candidate);
        if (!input.Exists || (input.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
            || input.Length > CandidateSizeLimit)
        {
            throw new InvalidDataException("Protected Evaluation requires a regular slugify.py no larger than 64 KiB.");
        }
        if (Directory.Exists(paths.Evaluation))
        {
            throw new InvalidOperationException("Protected Evaluation requires a fresh staging directory.");
        }

        Directory.CreateDirectory(paths.Evaluation);
        input.CopyTo(Path.Combine(paths.Evaluation, CandidateFile));
        var results = new List<SlugifyCheck>(cases.Length);
        var evaluator = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, token, workspaceOwner: "0:0",
            ledger: ledger, role: "evaluation");
        try
        {
            await IsolationChecks.VerifyExecutorAsync(evaluator, token);
            await evaluator.SeedAsync(paths.Evaluation, token, asWorkload: false);
            var staged = await evaluator.ProbeAsync("cd /workspace && find . -mindepth 1 -printf '%y %u %m %p\\n'", token);
            if (staged is not { ExitCode: 0, Output: "f root 444 ./slugify.py\n" })
            {
                throw new InvalidOperationException($"Protected Evaluation staged unexpected content: {staged.Output.Trim()}");
            }

            if (inspect is not null)
            {
                await inspect(evaluator, token);
            }

            var ready = await RunPythonAsync(evaluator, "print('ready')", [], token);
            if (ready is not { Status: "completed", ExitCode: 0, Output: "ready\n" })
            {
                throw new InvalidOperationException("The protected Python workload could not initialize.");
            }

            foreach (var check in cases)
            {
                var result = await RunPythonAsync(evaluator, Adapter, [check.Input], token);
                var outcome = result.Status switch
                {
                    "timeout" => EvaluationOutcome.TimedOut,
                    "oversize" => EvaluationOutcome.Failed,
                    "completed" => result.ExitCode == 0 && Matches(result.Output, check.Expected)
                        ? EvaluationOutcome.Passed : EvaluationOutcome.Failed,
                    _ => throw new InvalidOperationException("The protected workload returned an unknown status.")
                };
                results.Add(new SlugifyCheck(check.Name, outcome));
            }
        }
        finally
        {
            evaluator.Dispose();
            onCleanupVerified?.Invoke();
        }
        token.ThrowIfCancellationRequested();
        return [.. results];
    }

    private static async Task<ExecutorProcessResult> RunPythonAsync(
        MxcExecutor evaluator, string script, string[] arguments, CancellationToken token)
    {
        try
        {
            return await evaluator.RunToolAsync(
                ["/opt/sandbox/confine-workspace", "bash", "/usr/bin/python3", "-I", "-B", "-c", script, .. arguments],
                null, TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            await evaluator.KillWorkloadAsync();
        }
    }

    private static bool Matches(string output, string expected)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            return document.RootElement.ValueKind == JsonValueKind.String
                && document.RootElement.GetString() == expected;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record SlugifyCase(string Name, string Input, string Expected);
}
