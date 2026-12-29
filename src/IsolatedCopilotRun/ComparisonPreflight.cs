using ComparisonCore;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Mxc.Sdk.V1;
using MxcTaskNetwork;

namespace IsolatedCopilotRun;

public sealed class ComparisonPreflight : ISingleRunPreflight
{
    private const string ImageRepository = "comparemodels-comparison-python";
    public const string ModelId = "gpt-6.1-terra";
    private readonly string? _credential;

    internal ComparisonPreflight(string? credential = null) => _credential = credential;

    public static ComparisonPreflight FromEnvironment()
    {
        string? credential = Environment.GetEnvironmentVariable(SdkRuntimeGate.GitHubTokenVariable);
        Environment.SetEnvironmentVariable(SdkRuntimeGate.GitHubTokenVariable, null);
        return new ComparisonPreflight(credential);
    }

    internal static async Task<PreparedImage> PrepareImageAsync(Action<string> log, CancellationToken token) =>
        await RunImages.PrepareTaskImageAsync("python3", ImageRepository, log, token);

    internal static string ImageIdentity(PreparedImage image) => $"{image.ImageId}@sha256:{image.TarSha256}";

    internal static async Task<PreparedImage> LoadAgentImageAsync(bool cacheOnly, CancellationToken token)
    {
        string directory = Directory.CreateTempSubdirectory("comparison-agent-image-").FullName;
        try
        {
            return await SdkRuntimeGate.PrepareImageAsync(directory, token, comparison: true, cacheOnly: cacheOnly);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public async Task<PreparedRun> PrepareAsync(SingleRunDraft draft, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(draft.Prompt) || string.IsNullOrWhiteSpace(draft.PreparedEnvironment)
            || draft.ModelId != ModelId)
        {
            throw new ComparisonBlockedException($"Supply a coding prompt and prepared image identity. Only {ModelId} is verified.");
        }

        var check = new AcceptanceCheck("acceptance", draft.AcceptanceCommand, Arguments: draft.AcceptanceArguments);
        ProtectedLineEvaluation.Validate(check);
        if (SdkRuntimeGate.IsConfiguredCredential(_credential) &&
            new[] { draft.RepositoryPath, draft.Commit, draft.Prompt, draft.PreparedEnvironment }
                .Concat(check.Arguments).Any(value => value.Contains(_credential!, StringComparison.Ordinal)))
        {
            throw new ComparisonBlockedException("The draft contains the configured Copilot credential.");
        }
        var (commit, baseline) = await ComparisonGitSource.ReadAsync(draft.RepositoryPath, draft.Commit, cancellationToken);
        if (!baseline.Contains(check.Arguments[0]))
        {
            throw new ComparisonBlockedException("The protected acceptance command's script is not in the selected commit.");
        }
        if (SdkRuntimeGate.IsConfiguredCredential(_credential) && baseline.Files.Any(entry =>
            entry.Key.Contains(_credential!, StringComparison.Ordinal) ||
            Encoding.UTF8.GetString(entry.Value.Content).Contains(_credential!, StringComparison.Ordinal)))
        {
            throw new ComparisonBlockedException("The selected commit contains the configured Copilot credential.");
        }
        try
        {
            var image = await LoadTaskImageAsync(draft.PreparedEnvironment, cancellationToken);
            var wslVersion = await VerifyPlatformAsync(cancellationToken);
            string identity = baseline.GetIdentity();
            var report = await ProtectedLineEvaluation.EvaluateAsync(image, baseline, identity, check, cancellationToken, baseline: true);
            if (report.ExitCode is null)
            {
                throw new ComparisonBlockedException(report.Diagnostic ?? "The protected baseline check could not run.");
            }
            if (!SdkRuntimeGate.IsConfiguredCredential(_credential))
            {
                throw new ComparisonBlockedException("Local prerequisites and baseline check verified. "
                    + $"Set {SdkRuntimeGate.GitHubTokenVariable} for the app process before starting it. No model request was sent.");
            }
            var agent = await ReadPreparedAgentAsync(cancellationToken);
            await WithVerifiedSessionAsync(Guid.NewGuid(), image, agent, wslVersion, null, null, cancellationToken);
            return new(new("task", commit, draft.Prompt, draft.PreparedEnvironment,
                    TimeSpan.FromMinutes(10), ProtectedLineEvaluation.Timeout, [check], Path.GetFullPath(draft.RepositoryPath),
                    identity, ImageIdentity(agent)),
                new("fixed-enterprise", new(ModelStrategyKind.Fixed, ModelId), [.. SdkRuntimeGate.ToolNames],
                    ["Task networking blocked", "Agent GitHub sign-in only; guarded Enterprise inference",
                     "No web, MCP, or auto-continuation", "No host mounts, host tools, or publication"], []));
        }
        catch (RunInfrastructureException exception)
        {
            throw new ComparisonBlockedException(exception.Message);
        }
        catch (Exception exception) when (IsInfrastructure(exception))
        {
            throw new ComparisonBlockedException($"Protected preflight could not be verified ({exception.GetType().Name}). No model request was sent.");
        }
    }

    public async Task RevalidateAsync(PreparedRun run, CancellationToken cancellationToken)
    {
        try
        {
            var task = run.Task;
            ProtectedLineEvaluation.Validate(task.Checks.Single());
            await RecheckAsync(task.RepositoryPath, task.StartingCommit, task.BaselineIdentity, task.PreparedEnvironment,
                task.AgentEnvironment, run.Configuration, cancellationToken);
        }
        catch (Exception exception) when (IsInfrastructure(exception))
        {
            throw new ComparisonBlockedException($"Run prerequisites changed or could not be verified ({exception.GetType().Name}). No model request was sent.");
        }
    }

    internal async Task<(ComparisonSnapshot Snapshot, PreparedImage TaskImage, PreparedImage AgentImage, Version WslVersion)> RecheckAsync(
        string? path, string commit, string? baseline, string taskImage, string? agentImage, Configuration configuration,
        CancellationToken token)
    {
        if (configuration.Strategy != new ModelStrategy(ModelStrategyKind.Fixed, ModelId)
            || !configuration.Tools.SequenceEqual(SdkRuntimeGate.ToolNames)
            || !SdkRuntimeGate.IsConfiguredCredential(_credential)
            || path is null || baseline is null || agentImage is null)
        {
            throw new ComparisonBlockedException("The fixed strategy or pinned Run prerequisites are no longer available.");
        }
        var wslVersion = await VerifyPlatformAsync(token);
        var resolved = await ComparisonGitSource.ReadAsync(path, commit, token);
        if (resolved.Commit != commit || resolved.Snapshot.GetIdentity() != baseline)
        {
            throw new ComparisonBlockedException("The pinned Git snapshot no longer matches the approved identity.");
        }
        var task = await LoadTaskImageAsync(taskImage, token);
        var agent = await ReadPreparedAgentAsync(token);
        if (ImageIdentity(agent) != agentImage)
        {
            throw new ComparisonBlockedException("The prepared agent image no longer matches the approved identity.");
        }
        return (resolved.Snapshot, task, agent, wslVersion);
    }

    internal static async Task<PreparedImage> LoadTaskImageAsync(string identity, CancellationToken token)
    {
        PreparedImage image;
        try
        {
            image = await RunImages.PrepareTaskImageAsync("python3", ImageRepository, _ => { }, token, cacheOnly: true);
        }
        catch (FileNotFoundException)
        {
            throw new ComparisonBlockedException("The app's prepared Python image is missing. Run prepare-comparison-image first.");
        }
        if (ImageIdentity(image) != identity)
        {
            throw new ComparisonBlockedException("The prepared image identity does not match the app cache.");
        }
        return image;
    }

    private static async Task<PreparedImage> ReadPreparedAgentAsync(CancellationToken token)
    {
        try
        {
            return await LoadAgentImageAsync(cacheOnly: true, token);
        }
        catch (FileNotFoundException)
        {
            throw new ComparisonBlockedException("The pinned agent image is missing. Run prepare-comparison-agent-image first.");
        }
    }

    private static async Task<Version> VerifyPlatformAsync(CancellationToken token)
    {
        if (TaskNetworkPolicy.GetUnsupportedReason() is { } reason)
        {
            throw new ComparisonBlockedException(reason);
        }
        if (RunLedger.FindLeftover() is not null)
        {
            throw new ComparisonBlockedException("A previous MXC role release is unverified. Resolve the app's outstanding role ledger first.");
        }
        string versionLine = (await MxcRoles.ReadWslVersionAsync(token)).Split('\n')[0];
        int separator = versionLine.IndexOf(':');
        if (separator < 0 || !Version.TryParse(versionLine[(separator + 1)..].Trim(), out var wsl) || wsl < new Version(3, 0, 5))
        {
            throw new ComparisonBlockedException("WSL 3.0.5 or later is required and could not be verified.");
        }
        return wsl;
    }

    internal static bool IsInfrastructure(Exception exception) => exception is MxcException or IOException or TimeoutException
        or System.ComponentModel.Win32Exception or UnauthorizedAccessException or RemoteRpcException or SecretLeakException
        || exception is InvalidOperationException and not ComparisonBlockedException;

    internal async Task WithVerifiedSessionAsync(Guid id, PreparedImage task, PreparedImage agent, Version wslVersion,
        ComparisonSnapshot? baseline,
        Func<CopilotSession, SdkUsageEvidence, InferenceGuard, Task>? submit, CancellationToken token,
        Func<MxcExecutor, EvidenceStore, CancellationToken, Task>? capture = null)
    {
        if (_credential is not { } credential || !SdkRuntimeGate.IsConfiguredCredential(credential))
        {
            throw new ComparisonBlockedException("No verified Copilot credential is configured.");
        }
        if (RunLedger.FindLeftover() is not null)
        {
            throw new ComparisonBlockedException("A previous MXC role release is unverified.");
        }
        var paths = new RunPaths(Path.Combine(RunPaths.RunsRoot, $"comparison-{id:N}"));
        var evidence = new EvidenceStore(paths.Evidence);
        evidence.AddSecret(credential);
        var ledger = new RunLedger($"cm5-comparison-{id:N}", paths.Evidence);
        var report = new JsonObject
        {
            ["stage"] = "ExecutorSetup",
            ["windows"] = Environment.OSVersion.Version.ToString(),
            ["wsl"] = wslVersion.ToString(),
            ["mxc"] = MxcPlatform.NativeVersion.ToString()
        };
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            using var executor = await MxcExecutor.ProvisionAsync(task, MxcRoles.DeniedNetwork, setup.Token, ledger: ledger);
            if (baseline is not null)
            {
                await executor.SeedArchiveAsync(baseline.ToArchive(), setup.Token, asWorkload: true);
            }
            await SdkRuntimeGate.VerifyComparisonSessionAsync(paths, agent, executor, credential, ModelId, evidence,
                report, ledger, setup.Token, submit);
            if (capture is not null)
            {
                await capture(executor, evidence, token);
            }
        }
        catch (Exception exception) when (IsInfrastructure(exception)
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new RunInfrastructureException(
                $"Comparison session could not continue at {report["stage"]} ({exception.GetType().Name}).",
                CleanupStatus.Verified);
        }
        finally
        {
            CompleteSession(paths, ledger, evidence, report, retainReport: submit is not null);
        }
    }

    internal static void CompleteSession(RunPaths paths, RunLedger ledger, EvidenceStore evidence, JsonObject report,
        bool retainReport)
    {
        string? cleanupFailure = null;
        if (ledger.HasUnreleasedRoles)
        {
            cleanupFailure = "MXC role release was not verified. Check the outstanding role ledger.";
        }
        else
        {
            try
            {
                if (Directory.Exists(paths.Work))
                {
                    Directory.Delete(paths.Work, recursive: true);
                }
                if (!retainReport)
                {
                    Directory.Delete(paths.Root, recursive: true);
                }
                ledger.Close();
            }
            catch (Exception exception) when (IsInfrastructure(exception))
            {
                cleanupFailure = $"Comparison session storage could not be removed ({exception.GetType().Name}).";
                try
                {
                    ledger.Start("session-storage");
                }
                catch (Exception ledgerError) when (IsInfrastructure(ledgerError))
                {
                    cleanupFailure += $" The outstanding ledger could not be updated ({ledgerError.GetType().Name}).";
                }
            }
        }

        var cleanup = cleanupFailure is null ? CleanupStatus.Verified : CleanupStatus.Unverified;
        if (retainReport || cleanupFailure is not null)
        {
            report["cleanup"] = cleanup.ToString();
            report["cleanupDiagnostic"] = cleanupFailure;
            try
            {
                Directory.CreateDirectory(paths.Evidence);
                evidence.WriteJson("session.json", report);
            }
            catch (Exception exception) when (IsInfrastructure(exception))
            {
                string diagnostic = $"Comparison session evidence could not be saved ({exception.GetType().Name}).";
                throw new RunInfrastructureException(cleanupFailure is null ? diagnostic : $"{cleanupFailure} {diagnostic}", cleanup);
            }
        }
        if (cleanupFailure is not null)
        {
            throw new RunInfrastructureException(cleanupFailure, cleanup);
        }
    }
}
