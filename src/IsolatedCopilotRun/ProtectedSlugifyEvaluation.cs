using System.Text.Json;
using Microsoft.WSL.Containers;
using WslContainerFeasibility;

namespace IsolatedCopilotRun;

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

    // Call only after the Task executor has stopped. Only the fixed candidate file crosses the boundary.
    internal static async Task<SlugifyCheck[]> EvaluateAsync(
        RunPaths paths, PreparedImage image, CancellationToken cancellationToken, Action? onCleanupVerified = null)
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
        string name = $"cmslug-{Guid.NewGuid():N}"[..20];
        var results = new List<SlugifyCheck>(cases.Length);
        bool containerReleased = true;
        using var session = Wsl.StartSession(name, paths.SessionStorage("slugify-eval"));
        try
        {
            await Wsl.LoadImageAsync(session, image, token);
            containerReleased = false;
            using var evaluator = Wsl.CreateRoleContainer(session, image, name, ContainerNetworkingMode.None,
                [new ContainerVolume(paths.Evaluation, PermissionPolicy.Workspace, true)]);
            try
            {
                var inspection = Wsl.Inspect(evaluator);
                await IsolationChecks.VerifyRolePrivilegeAsync(evaluator, inspection, name, image,
                    ContainerNetworkingMode.None, IsolationChecks.ExecutorDrop, token);
                await Wsl.VerifyHostMountsAsync(evaluator, inspection, [$"{PermissionPolicy.Workspace} ro"], token);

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
                ContainerOperations.StopAndDeleteContainer(evaluator);
                if (evaluator.State != ContainerState.Deleted)
                {
                    throw new InvalidOperationException("The Evaluation container was not deleted.");
                }
                containerReleased = true;
            }
        }
        finally
        {
            session.Terminate();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await Wsl.VerifySessionTerminatedAsync(name, cleanup.Token);
            if (containerReleased)
            {
                onCleanupVerified?.Invoke();
            }
        }

        token.ThrowIfCancellationRequested();
        return [.. results];
    }

    private static async Task<ExecutorProcessResult> RunPythonAsync(
        Container evaluator, string script, string[] arguments, CancellationToken token)
    {
        try
        {
            return await Wsl.RunExecutorToolAsync(evaluator,
                ["/opt/sandbox/confine-workspace", "bash", "/usr/bin/python3", "-I", "-B", "-c", script, .. arguments],
                null, TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            await Wsl.KillWorkloadAsync(evaluator);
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
