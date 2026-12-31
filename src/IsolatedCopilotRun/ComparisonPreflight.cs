using System.Collections.Immutable;
using ComparisonCore;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Mxc.Sdk.V1;
using MxcTaskNetwork;

namespace IsolatedCopilotRun;

public sealed partial class ComparisonPreflight : IComparisonPreflight
{
    private const string ImageRepository = "comparemodels-comparison-python";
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

    /// <summary>
    /// Reads the signed-in account's catalog through a verified agent workload. A session is created without a model only
    /// to read its catalog's endpoint data; no prompt or model request is sent.
    /// </summary>
    public async Task<ImmutableArray<StrategyAvailability>> DiscoverStrategiesAsync(CancellationToken cancellationToken)
    {
        if (!SdkRuntimeGate.IsConfiguredCredential(_credential))
        {
            throw new ComparisonBlockedException($"Set {SdkRuntimeGate.GitHubTokenVariable} for the app process before starting it "
                + "to discover the account's Model strategies. No model request was sent.");
        }
        try
        {
            var wslVersion = await VerifyPlatformAsync(cancellationToken);
            var image = await PrepareImageAsync(_ => { }, cancellationToken);
            var agent = await ReadPreparedAgentAsync(cancellationToken);
            ImmutableArray<StrategyAvailability>? catalog = null;
            await WithVerifiedSessionAsync(Guid.NewGuid(), "", image, agent, wslVersion, null, null, cancellationToken,
                catalog: list =>
                {
                    catalog = list;
                    return Task.CompletedTask;
                });
            return catalog ?? throw new ComparisonBlockedException("The runtime returned no model catalog. No model request was sent.");
        }
        catch (RunInfrastructureException exception)
        {
            throw new ComparisonBlockedException($"{exception.Message} No model request was sent.");
        }
        catch (Exception exception) when (IsInfrastructure(exception))
        {
            throw new ComparisonBlockedException(
                $"Model strategy discovery could not be verified ({exception.GetType().Name}). No model request was sent.");
        }
    }

    /// <summary>Refuses any strategy the protected Run path cannot enforce. Nothing is substituted.</summary>
    internal static void ValidateStrategies(ImmutableArray<ConfigurationDraft> configurations)
    {
        if (configurations.IsDefaultOrEmpty)
        {
            throw new ComparisonBlockedException("Select at least one Configuration.");
        }
        foreach (var configuration in configurations)
        {
            if (configuration.Strategy.Kind != ModelStrategyKind.Fixed)
            {
                throw new ComparisonBlockedException($"Configuration '{configuration.Name}' requests {configuration.Strategy.Kind}, "
                    + "which is not verified for protected Runs on this runtime: the host inference guard admits only exact fixed-model "
                    + "requests. It was not substituted. No model request was sent.");
            }
            if (!SdkRuntimeGate.IsModelId(configuration.Strategy.ModelId))
            {
                throw new ComparisonBlockedException($"Configuration '{configuration.Name}' needs an exact model ID.");
            }
            Effective(configuration);
        }
    }

    public bool ContainsCredential(string? value) =>
        SdkRuntimeGate.IsConfiguredCredential(_credential) && value?.Contains(_credential!, StringComparison.Ordinal) == true;

    public ImmutableArray<ConfigurationControl> DescribeControls() => Controls;

    /// <summary>Recorded in every effective Configuration: what each session asks the runtime to turn off instead of inheriting.</summary>
    internal const string AmbientIsolation = "Requested off (runtime suppression unverified): host config discovery, custom "
        + "instruction files, skills, hooks, memory, cross-session store, embedding retrieval, tool search and session telemetry; "
        + "only the exact initialized tool set is verified";

    private static readonly string Pinned = $"Pinned SDK {SdkRuntimeGate.SdkVersion}, runtime {SdkRuntimeGate.RuntimeVersion}";

    private static ConfigurationControl Advanced(AdvancedSdkControl control, bool enabled, ControlSupport support, string note) =>
        new(ConfigurationText.Describe(new(control, enabled)), support, $"{Pinned}: {note}", Option: new(control, enabled));

    private const string FreshState = "each Run's agent workload starts with empty state and is deleted afterwards";

    /// <summary>The capability matrix for the pinned SDK and runtime with this strategy (fixed model, protected MXC Run).</summary>
    internal static readonly ImmutableArray<ConfigurationControl> Controls =
    [
        .. SdkRuntimeGate.ToolNames.Select(tool => new ConfigurationControl($"Tool: {tool}", ControlSupport.Verified,
            "Host-owned tool run in the executor. Preflight and each Run verify the session initializes exactly the visible tools.",
            tool)),
        new("Tool permission denial", ControlSupport.Verified, "Enforced by the host for every model: a denied tool stays "
            + "visible, the executor refuses to dispatch it, and each runtime permission request for it is rejected without "
            + "prompting and recorded. Denial is separate from tool visibility and from the Task network policy."),
        new("Reasoning effort", ControlSupport.Experimental, "Offered only from the model's catalog list. Set through the SDK "
            + "session options and refused unless the session reports the requested effort; never substituted."),
        new("Reasoning summary", ControlSupport.Unsupported, "Not configurable here; disabling summaries would not disable reasoning."),
        new("Task network: blocked", ControlSupport.Verified, "The Task workload has no network route, proxy or DNS; every "
            + "preflight and Run probes this. Model inference goes only through the app's guard and is not Task network access."),
        new("Task network: allowlisted", ControlSupport.Unsupported, "Not available: the MXC 1.3.0 WSLc lifecycle executor cannot "
            + "enforce a destination allowlist for the Task workload, so it is refused rather than run with another policy."),
        new("Task network: unrestricted", ControlSupport.Unsupported, "Not available: the MXC 1.3.0 WSLc lifecycle executor gives "
            + "an allowed-egress workload no usable route, so it is refused rather than run with another policy."),
        new("Web tools", ControlSupport.Unsupported, "Not available: the host inference guard refuses provider-hosted tools. "
            + "This is separate from the Task network policy."),
        new("Local MCP servers", ControlSupport.Verified, "Each server runs from the Task environment in its own token-free, "
            + "network-denied workload with read-only Task files; only allowlisted tools with a bounded input schema are offered, "
            + "and the host relays every call. Preflight starts the configured command in that sandbox before preparation "
            + "completes."),
        new("Remote MCP servers", ControlSupport.Unsupported, "Not available: no verified way to grant a remote endpoint its own "
            + "credential without exposing the agent's."),
        Advanced(AdvancedSdkControl.Memory, false, ControlSupport.Unverified, "every session requests memory off, the verified "
            + $"initialized tool set has no memory tool, and {FreshState}, but no runtime readback or "
            + "independent check confirms that memory context is suppressed, so carryover inside the runtime is not ruled out."),
        Advanced(AdvancedSdkControl.Memory, true, ControlSupport.Unsupported, "no supported way to start memory empty or from a "
            + "fixed Task seed inside the Task workload; the SDK memory store callback is experimental."),
        Advanced(AdvancedSdkControl.Skills, false, ControlSupport.Unverified, "every session requests skills off with no skill "
            + "directories, and the verified initialized tool set has no skill tool; but no runtime readback or independent check "
            + "confirms that skill context is suppressed."),
        Advanced(AdvancedSdkControl.Skills, true, ControlSupport.Unsupported, "no verified way to select skills explicitly inside "
            + "the Task workload."),
        Advanced(AdvancedSdkControl.AgentDelegation, false, ControlSupport.Verified, "preflight and every Run check the exact "
            + "initialized tool set, so no delegation or sub-agent tool is exposed; custom agents and agent discovery are not "
            + "claimed disabled."),
        Advanced(AdvancedSdkControl.AgentDelegation, true, ControlSupport.Unsupported, "sub-agents would act outside the host-owned "
            + "tool verification."),
        Advanced(AdvancedSdkControl.Retrieval, false, ControlSupport.Unverified, "every session requests embedding retrieval "
            + $"skipped and the cross-session store off, and {FreshState}; but no runtime readback or independent check confirms "
            + "that retrieved context is suppressed."),
        Advanced(AdvancedSdkControl.Retrieval, true, ControlSupport.Unsupported, "cross-session retrieval could carry content from "
            + "earlier attempts."),
        Advanced(AdvancedSdkControl.ToolSearch, false, ControlSupport.Verified, "tool search is off, and the verified initialized "
            + "tool set would refuse a deferred or search tool."),
        Advanced(AdvancedSdkControl.ToolSearch, true, ControlSupport.Unsupported, "deferred tools would defeat the exact tool-set "
            + "verification."),
        Advanced(AdvancedSdkControl.ContextManagement, false, ControlSupport.Unverified, "the runtime default applies and the "
            + "session does not report whether it compacted context."),
        Advanced(AdvancedSdkControl.ContextManagement, true, ControlSupport.Unverified, "the runtime default applies and the "
            + "session does not report whether it compacted context."),
        Advanced(AdvancedSdkControl.Citations, false, ControlSupport.Unverified, "not set; the runtime does not report it."),
        Advanced(AdvancedSdkControl.Citations, true, ControlSupport.Experimental, "the SDK marks EnableCitations experimental; "
            + "never enabled."),
        Advanced(AdvancedSdkControl.Telemetry, false, ControlSupport.Unverified, "every session requests session telemetry off, but "
            + "the runtime does not report it back."),
        Advanced(AdvancedSdkControl.Telemetry, true, ControlSupport.Unsupported, "not offered; every session requests session telemetry off."),
        Advanced(AdvancedSdkControl.FileTracking, false, ControlSupport.Unverified, "the runtime default applies and is not reported; "
            + "the Run's changes are captured from the workspace patch."),
        Advanced(AdvancedSdkControl.FileTracking, true, ControlSupport.Unverified, "the runtime default applies and is not reported; "
            + "the Run's changes are captured from the workspace patch."),
        new(AdvancedSdkSettings.InstructionsControl, ControlSupport.Unverified, $"{Pinned}: custom instruction files are "
            + "requested off, suppression unverified; selected instruction text would need the session system message, and no check confirms the session applied "
            + "it, so it is refused.")
    ];

    public async Task<PreparedComparison> PrepareAsync(ComparisonDraft draft, CancellationToken cancellationToken)
    {
        var task = draft.Task;
        if (new[] { task.RepositoryPath, task.Commit, task.Prompt, task.Packages, task.SetupCommand, task.AcceptanceCommand }
                .Concat(task.AcceptanceArguments.IsDefault ? [] : task.AcceptanceArguments)
                .Concat(draft.Configurations.IsDefault ? []
                    : draft.Configurations.SelectMany(configuration => configuration.SettingsText()))
                .Any(ContainsCredential))
        {
            throw new UnsafeDraftException("The draft contains the configured Copilot credential, so it was not saved.");
        }
        if (string.IsNullOrWhiteSpace(task.Prompt))
        {
            throw new ComparisonBlockedException("Supply a coding prompt.");
        }
        ValidateStrategies(draft.Configurations);
        if (task.Limits.CpuCount is not null || task.Limits.MemoryMiB is not null)
        {
            throw new ComparisonBlockedException("The stable MXC 1.3.0 WSLc backend cannot enforce CPU or memory limits, so the Task "
                + "cannot launch with them. Clear both limits; the execution limit is enforced.");
        }
        if (!TaskLimits.IsSupportedRunTimeout(task.Limits.RunTimeout))
        {
            throw new ComparisonBlockedException($"Set an execution limit from {TaskLimits.MinRunTimeout.TotalMinutes:0} to "
                + $"{TaskLimits.MaxRunTimeout.TotalMinutes:0} minutes; the agent workload's lifetime is bounded to match it.");
        }
        string packages = NormalizePackages(task.Packages);
        ValidateSetup(task.SetupCommand);

        var check = new AcceptanceCheck("acceptance", task.AcceptanceCommand, Arguments: task.AcceptanceArguments);
        ProtectedLineEvaluation.Validate(check);
        var (commit, baseline) = await ComparisonGitSource.ReadAsync(task.RepositoryPath, task.Commit, cancellationToken);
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
            PreparedImage image;
            try
            {
                image = await RunImages.PrepareTaskImageAsync(packages, ImageRepository, _ => { }, cancellationToken);
            }
            catch (Exception exception) when (IsInfrastructure(exception))
            {
                throw new TaskPreparationException(new(PreparationStatus.Blocked,
                    $"The Task image could not be built from packages '{packages}' ({exception.GetType().Name}). "
                    + "Check the Debian package names; building needs network access to the package archive.", commit));
            }
            string environment = ImageIdentity(image);
            var wslVersion = await VerifyPlatformAsync(cancellationToken);
            string identity = baseline.GetIdentity();
            var (state, setupExit, setupFailure) = draft.RetainedState is { } retained
                && await TryLoadPreparedStateAsync(retained, cancellationToken) is { } reused
                    ? (reused, string.IsNullOrWhiteSpace(task.SetupCommand) ? null : 0, null)
                    : await RunSetupAsync(image, baseline, task.SetupCommand, cancellationToken);
            if (state is null)
            {
                throw new TaskPreparationException(new(PreparationStatus.SetupFailed, setupFailure, commit, environment,
                    SetupExitCode: setupExit));
            }
            string prepared = state.GetIdentity();
            if (prepared != identity)
            {
                await RetainPreparedStateAsync(state, prepared, cancellationToken);
            }
            var report = state.Contains(check.Arguments[0])
                ? await ProtectedLineEvaluation.EvaluateAsync(image, state, prepared, check, cancellationToken, baseline: true)
                : new(check.Id, null, Diagnostic: "Setup removed the checked script.");
            if (report.ExitCode is null)
            {
                throw new TaskPreparationException(new(PreparationStatus.EvaluatorUnavailable,
                    $"The protected baseline check could not run: {report.Diagnostic ?? "no result"} "
                    + "Fix the Task packages or acceptance check before launching. No model request was sent.",
                    commit, environment, prepared, setupExit));
            }
            var preparation = new TaskPreparation(PreparationStatus.Ready, report.Diagnostic, commit, environment, prepared,
                setupExit, report.ExitCode);
            if (!SdkRuntimeGate.IsConfiguredCredential(_credential))
            {
                throw Admission(preparation, "Local prerequisites and baseline check verified. "
                    + $"Set {SdkRuntimeGate.GitHubTokenVariable} for the app process before starting it. No model request was sent.");
            }
            PreparedImage agent;
            try
            {
                agent = await ReadPreparedAgentAsync(cancellationToken);
            }
            catch (ComparisonBlockedException exception) when (exception is not TaskPreparationException)
            {
                throw Admission(preparation, exception.Message);
            }
            catch (RunInfrastructureException exception)
            {
                throw Admission(preparation, exception.Message);
            }
            catch (Exception exception) when (IsInfrastructure(exception))
            {
                throw Admission(preparation, $"The prepared agent image could not be verified ({exception.GetType().Name}). "
                    + "No model request was sent.");
            }
            var configurations = ImmutableArray.CreateBuilder<Configuration>();
            foreach (var configuration in draft.Configurations)
            {
                var (refusal, admitted) = await VerifyAdmissionAsync(image, agent, wslVersion, Effective(configuration), state,
                    cancellationToken);
                if (refusal is not null)
                {
                    throw Admission(preparation, refusal);
                }
                configurations.Add(admitted);
            }
            return new(new("task", commit, task.Prompt, environment, task.Limits.RunTimeout, ProtectedLineEvaluation.Timeout, [check],
                    Path.GetFullPath(task.RepositoryPath), identity, ImageIdentity(agent), task.SetupCommand, prepared),
                configurations.ToImmutable(),
                preparation);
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

    internal static Configuration Effective(string name, ModelStrategy strategy) =>
        Effective(new(name, strategy));

    internal static Configuration Effective(ConfigurationDraft draft)
    {
        var visible = draft.AvailableTools.IsDefault ? [.. SdkRuntimeGate.ToolNames] : Normalize(draft.AvailableTools, "visible");
        var denied = draft.DeniedTools.IsDefault ? [] : Normalize(draft.DeniedTools, "denied");
        if (denied.Any(tool => !visible.Contains(tool)))
        {
            throw new ComparisonBlockedException($"Configuration '{draft.Name}' denies a tool that is not visible.");
        }
        // The values the pinned SDK documents for a session's reasoning effort; the model's own list is checked at admission.
        if (draft.ReasoningEffort is not null && !SdkRuntimeGate.IsSessionReasoningEffort(draft.ReasoningEffort))
        {
            throw new ComparisonBlockedException($"Configuration '{draft.Name}' requests an unverified reasoning effort.");
        }
        if (draft.TaskNetwork != TaskNetworkMode.Blocked || draft.WebTools)
        {
            throw new ComparisonBlockedException($"Configuration '{draft.Name}' requests "
                + (draft.WebTools ? "web tools" : $"{draft.TaskNetwork} Task networking") + ", which this runtime cannot enforce: "
                + "the MXC 1.3.0 WSLc executor offers only a network-denied Task workload, and the host inference guard refuses "
                + "provider-hosted tools. It was not substituted. No model request was sent.");
        }
        try
        {
            draft.Advanced?.Validate();
            draft.Advanced?.EnsureSupported(Controls);
        }
        catch (Exception exception) when (exception is ArgumentException or ComparisonBlockedException)
        {
            throw new ComparisonBlockedException($"Configuration '{draft.Name}': {exception.Message}");
        }
        var servers = draft.McpServers.IsDefault ? [] : draft.McpServers;
        return new(draft.Name, draft.Strategy, visible,
            ["Task networking blocked", "Agent GitHub sign-in only; guarded Enterprise inference, not Task network access",
             "Exact model allowlist; no Auto or Fusion routing", "No web tools",
             .. servers.Length == 0 ? ["No MCP servers"] : servers.Select(server => $"Local MCP server {server.Name}: "
                 + $"{string.Join(", ", server.AllowedTools.Order(StringComparer.Ordinal))}; token-free, network-denied workload "
                 + "with read-only Task files"),
             "No auto-continuation", "No host mounts, host tools, or publication", AmbientIsolation], [], denied,
            draft.ReasoningEffort, McpServers: draft.McpServers.IsDefaultOrEmpty ? default : draft.McpServers,
            Advanced: draft.Advanced is { IsEmpty: false } advanced ? advanced : null);

        ImmutableArray<string> Normalize(ImmutableArray<string> names, string kind)
        {
            if (names.Length > SdkRuntimeGate.ToolNames.Length)
            {
                throw new ComparisonBlockedException($"Configuration '{draft.Name}' may list at most {SdkRuntimeGate.ToolNames.Length} {kind} tools.");
            }
            if (names.Any(name => !SdkRuntimeGate.IsHostOwnedToolName(name)))
            {
                throw new ComparisonBlockedException($"Configuration '{draft.Name}' lists an unknown {kind} tool.");
            }
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            {
                throw new ComparisonBlockedException($"Configuration '{draft.Name}' lists a duplicate {kind} tool.");
            }
            return [.. names.Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// Opens a verified session for one exact model: the account catalog must enable it and the runtime must enforce it as
    /// the only allowed model, initialize exactly its visible tools and apply its reasoning effort. Returns the refusal, or
    /// null when admitted. No model request is sent.
    /// </summary>
    private async Task<(string? Refusal, Configuration Admitted)> VerifyAdmissionAsync(PreparedImage image, PreparedImage agent,
        Version wslVersion, Configuration configuration, ComparisonSnapshot mcpState, CancellationToken cancellationToken)
    {
        string model = configuration.Strategy.ModelId!;
        string prefix = $"Configuration '{configuration.Id}' ({model}) was not admitted for this account and runtime";
        var admitted = configuration;
        try
        {
            // Local MCP tool contracts are fixed here, so a server that later advertises other tools is refused.
            await WithVerifiedSessionAsync(Guid.NewGuid(), model, image, agent, wslVersion, null, null, cancellationToken,
                configuration: configuration, mcpState: mcpState, admitted: bridges => admitted = configuration with
                {
                    McpServers = [.. bridges.Select(bridge => bridge.Server with { Contract = bridge.Contract })]
                });
            return (null, admitted);
        }
        catch (ComparisonBlockedException exception) when (exception is not TaskPreparationException)
        {
            return ($"{prefix}: {exception.Message} It was not substituted.", configuration);
        }
        catch (RunInfrastructureException exception)
        {
            return ($"{prefix}: {exception.Message} It was not substituted. No model request was sent.", configuration);
        }
        catch (Exception exception) when (IsInfrastructure(exception))
        {
            return ($"{prefix} ({exception.GetType().Name}). It was not substituted. No model request was sent.", configuration);
        }
    }

    // The Task is prepared; only Run admission was refused, so its preparation evidence is kept with the reason.
    private static TaskPreparationException Admission(TaskPreparation preparation, string message) =>
        new(preparation with { Diagnostic = message }, message);

    internal static readonly TimeSpan SetupTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Accepts only Debian package names (optionally pinned with =version) for the app-owned image recipe.</summary>
    internal static string NormalizePackages(string packages)
    {
        string[] names = packages.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (names.Length > 64 || names.Any(name => !PackageName().IsMatch(name)))
        {
            throw new ComparisonBlockedException("Supply Debian package names, optionally as name=version. Image references, "
                + "tags, and registries are not accepted: the app builds each Task on its own digest-pinned base image.");
        }
        return string.Join(' ', names);
    }

    internal static void ValidateSetup(string setup)
    {
        if (setup.Length > 4096 || setup.Contains('\0'))
        {
            throw new ComparisonBlockedException("The setup command must be at most 4096 characters.");
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[a-z0-9][a-z0-9.+-]{0,99}(=[A-Za-z0-9.+:~-]{1,100})?\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex PackageName();

    /// <summary>Runs setup once as the confined, network-denied workload and returns the resulting workspace.</summary>
    private static async Task<(ComparisonSnapshot? State, int? ExitCode, string? Diagnostic)> RunSetupAsync(
        PreparedImage image, ComparisonSnapshot baseline, string setup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(setup))
        {
            return (baseline, null, null);
        }
        var ledger = new RunLedger($"cm5-comparison-{Guid.NewGuid():N}", "Task setup");
        try
        {
            using var role = await MxcExecutor.ProvisionAsync(image, MxcRoles.DeniedNetwork, cancellationToken,
                ledger: ledger, role: "task-setup");
            await IsolationChecks.VerifyExecutorAsync(role, cancellationToken);
            if (!await ProtectedLineEvaluation.VerifyDeniedNetworkAsync(role, cancellationToken))
            {
                throw new InvalidOperationException("The setup network boundary could not be verified.");
            }
            await role.SeedArchiveAsync(baseline.ToArchive(), cancellationToken, asWorkload: true);
            ExecutorProcessResult result;
            try
            {
                result = await role.RunToolAsync(["/opt/sandbox/confine-workspace", "bash", "/bin/bash", "-c", setup],
                    null, SetupTimeout, cancellationToken);
            }
            finally
            {
                await role.KillWorkloadAsync();
            }
            if (result.Status != "completed")
            {
                return (null, null, result.Status == "timeout"
                    ? $"Setup exceeded its {SetupTimeout.TotalMinutes:0}-minute limit." : "Setup produced more output than the app retains.");
            }
            if (result.ExitCode == 91 && result.Output.Contains("confine-workspace: unavailable", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The setup workspace confinement is unavailable.");
            }
            if (result.ExitCode != 0)
            {
                string tail = result.Output.Length > 2000 ? result.Output[^2000..] : result.Output;
                return (null, result.ExitCode, $"Setup exited with status {result.ExitCode}. Setup runs without network access "
                    + $"as the workload user; install tools through the Task packages.\n{tail.TrimEnd()}");
            }
            var empty = await role.WorkloadProbeAsync("find /workspace -mindepth 1 -type d -empty | head -n 1", cancellationToken);
            if (empty.ExitCode != 0 || empty.Output.Trim().Length != 0)
            {
                return (null, 0, "Setup left an empty directory, which the prepared state cannot retain. "
                    + "Add a placeholder file to directories that later steps need.");
            }
            try
            {
                var state = await ComparisonSnapshot.FromArchiveAsync(
                    await role.CaptureAsync(cancellationToken, ComparisonSnapshot.MaxTarSize), cancellationToken);
                return (state, 0, null);
            }
            catch (InvalidDataException)
            {
                return (null, 0, $"The prepared workspace has unsupported files or exceeds {ComparisonSnapshot.MaxFiles} files "
                    + $"or {ComparisonSnapshot.MaxBytes / (1024 * 1024)} MiB.");
            }
        }
        finally
        {
            if (!ledger.Close())
            {
                throw new RunInfrastructureException(
                    "Task setup release was not verified. Resolve the app's outstanding role ledger.", CleanupStatus.Unverified);
            }
        }
    }

    private static string PreparedStatePath(string identity) =>
        Path.Combine(RunImages.CacheDirectory, "prepared", identity + ".tar");

    private static async Task RetainPreparedStateAsync(ComparisonSnapshot state, string identity, CancellationToken token)
    {
        string path = PreparedStatePath(identity);
        if (await TryLoadPreparedStateAsync(identity, token) is not null)
        {
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string partial = $"{path}.{Guid.NewGuid():N}.partial";
        await File.WriteAllBytesAsync(partial, state.ToArchive(), token);
        File.Move(partial, path, overwrite: true);
    }

    private static async Task<ComparisonSnapshot?> TryLoadPreparedStateAsync(string identity, CancellationToken token)
    {
        try
        {
            return await LoadPreparedStateAsync(identity, token);
        }
        catch (Exception exception) when (exception is ComparisonBlockedException or InvalidDataException)
        {
            return null;
        }
    }

    internal static async Task<ComparisonSnapshot> LoadPreparedStateAsync(string identity, CancellationToken token)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(identity, @"\A[0-9a-f]{64}\z"))
        {
            throw new ComparisonBlockedException("The Task's prepared starting state identity is invalid. Prepare the Task again.");
        }
        byte[] archive;
        try
        {
            archive = await File.ReadAllBytesAsync(PreparedStatePath(identity), token);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ComparisonBlockedException("The Task's prepared starting state is missing. Prepare the Task again.");
        }
        var state = await ComparisonSnapshot.FromArchiveAsync(archive, token);
        if (state.GetIdentity() != identity)
        {
            throw new ComparisonBlockedException("The Task's retained starting state no longer matches its identity. Prepare the Task again.");
        }
        return state;
    }

    public async Task RevalidateAsync(PreparedComparison comparison, CancellationToken cancellationToken)
    {
        try
        {
            var task = comparison.Task;
            ProtectedLineEvaluation.Validate(task.Checks.Single());
            if (comparison.Configurations.IsDefaultOrEmpty)
            {
                throw new ComparisonBlockedException("The approved Comparison has no Configuration.");
            }
            foreach (var configuration in comparison.Configurations)
            {
                VerifyConfiguration(configuration);
            }
            var inputs = await RecheckAsync(task.RepositoryPath, task.StartingCommit, task.BaselineIdentity, task.PreparedEnvironment,
                task.AgentEnvironment, task.PreparedState, comparison.Configurations[0], cancellationToken);
            // Every strategy is admitted again before the first Run, so a later strategy cannot fail after billable work began.
            foreach (var configuration in comparison.Configurations)
            {
                if ((await VerifyAdmissionAsync(inputs.TaskImage, inputs.AgentImage, inputs.WslVersion, configuration,
                    inputs.Snapshot, cancellationToken)).Refusal is { } refusal)
                {
                    throw new ComparisonBlockedException(refusal);
                }
            }
        }
        catch (Exception exception) when (IsInfrastructure(exception) || exception is InvalidDataException)
        {
            throw new ComparisonBlockedException($"Run prerequisites changed or could not be verified ({exception.GetType().Name}). No model request was sent.");
        }
    }

    /// <summary>Verifies the pinned inputs and returns the retained prepared starting state as the Run snapshot.</summary>
    internal async Task<(ComparisonSnapshot Snapshot, PreparedImage TaskImage, PreparedImage AgentImage, Version WslVersion)> RecheckAsync(
        string? path, string commit, string? baseline, string taskImage, string? agentImage, string? preparedState,
        Configuration configuration, CancellationToken token)
    {
        VerifyConfiguration(configuration);
        if (!SdkRuntimeGate.IsConfiguredCredential(_credential)
            || path is null || baseline is null || agentImage is null || preparedState is null)
        {
            throw new ComparisonBlockedException("The pinned Run prerequisites are no longer available.");
        }
        var wslVersion = await VerifyPlatformAsync(token);
        var resolved = await ComparisonGitSource.ReadAsync(path, commit, token);
        if (resolved.Commit != commit || resolved.Snapshot.GetIdentity() != baseline)
        {
            throw new ComparisonBlockedException("The pinned Git snapshot no longer matches the approved identity.");
        }
        var state = preparedState == baseline ? resolved.Snapshot : await LoadPreparedStateAsync(preparedState, token);
        var task = await LoadTaskImageAsync(taskImage, token);
        var agent = await ReadPreparedAgentAsync(token);
        if (ImageIdentity(agent) != agentImage)
        {
            throw new ComparisonBlockedException("The prepared agent image no longer matches the approved identity.");
        }
        return (state, task, agent, wslVersion);
    }

    private static void VerifyConfiguration(Configuration configuration)
    {
        var expected = Effective(new(configuration.Id, configuration.Strategy, configuration.Tools,
            configuration.DeniedTools, configuration.ReasoningEffort, configuration.TaskNetwork, configuration.WebTools,
            configuration.McpServers, configuration.Advanced));
        if (configuration.Strategy.Kind != ModelStrategyKind.Fixed || !SdkRuntimeGate.IsModelId(configuration.Strategy.ModelId)
            || configuration.Tools.IsDefault || !configuration.Tools.SequenceEqual(expected.Tools)
            || (!configuration.DeniedTools.IsDefault && !configuration.DeniedTools.SequenceEqual(expected.DeniedTools))
            || configuration.Permissions.IsDefault || !configuration.Permissions.SequenceEqual(expected.Permissions)
            || !configuration.InitialContext.IsDefaultOrEmpty
            || (!configuration.McpServers.IsDefault && configuration.McpServers.Any(server => server.Contract is not { } contract
                || !System.Text.RegularExpressions.Regex.IsMatch(contract, @"\A[0-9a-f]{64}\z"))))
        {
            throw new ComparisonBlockedException($"Configuration '{configuration.Id}' no longer matches a verified fixed-model setup.");
        }
    }

    /// <summary>Loads a cached Task image by its retained digest identity; the recipe is never resolved again.</summary>
    internal static async Task<PreparedImage> LoadTaskImageAsync(string identity, CancellationToken token)
    {
        int separator = identity.IndexOf('@');
        string directory = Path.Combine(RunImages.CacheDirectory, "images");
        if (separator > 0 && Directory.Exists(directory))
        {
            foreach (string idPath in Directory.EnumerateFiles(directory, ImageRepository + "-*.tar.id"))
            {
                string tarPath = idPath[..^".id".Length];
                if ((await File.ReadAllTextAsync(idPath, token)).Trim() != identity[..separator] || !File.Exists(tarPath))
                {
                    continue;
                }
                string name = Path.GetFileNameWithoutExtension(tarPath);
                var image = new PreparedImage($"{ImageRepository}:{name[(ImageRepository.Length + 1)..]}", identity[..separator],
                    tarPath, await RunImages.HashFileAsync(tarPath, token));
                if (ImageIdentity(image) == identity)
                {
                    return image;
                }
            }
        }
        throw new ComparisonBlockedException("The Task's prepared image is no longer in the app cache with its retained digest. "
            + "Prepare the Task again; a rebuilt image is a new Task environment.");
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

    /// <summary>
    /// Runs a verified session for <paramref name="model"/>, or only reads the catalog when <paramref name="catalog"/> is set.
    /// Host tools stop accepting and cancel their calls once <paramref name="toolStop"/> is cancelled, and report their
    /// calls to <paramref name="events"/>. The agent workload lives for <paramref name="runTimeout"/> plus setup and capture.
    /// </summary>
    internal async Task WithVerifiedSessionAsync(Guid id, string model, PreparedImage task, PreparedImage agent, Version wslVersion,
        ComparisonSnapshot? baseline,
        Func<CopilotSession, SdkUsageEvidence, InferenceGuard, Task>? submit, CancellationToken token,
        Func<MxcExecutor, EvidenceStore, CancellationToken, Task>? capture = null, Func<ImmutableArray<StrategyAvailability>, Task>? catalog = null,
        TimeSpan? runTimeout = null, IProgress<ExecutionEvent>? events = null, CancellationToken toolStop = default,
        Configuration? configuration = null, ComparisonSnapshot? mcpState = null, Action<IReadOnlyList<McpBridge>>? admitted = null)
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
        var servers = configuration is null || configuration.McpServers.IsDefault ? [] : configuration.McpServers;
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromMinutes(3) + McpSetupBudget * servers.Length);
        try
        {
            MxcExecutor? executor = null;
            var workloads = new List<MxcExecutor>();
            try
            {
                events?.Report(new(RunEventKind.Stage, "ExecutorSetup"));
                executor = await MxcExecutor.ProvisionAsync(task, MxcRoles.DeniedNetwork, setup.Token, ledger: ledger);
                if (baseline is not null)
                {
                    await executor.SeedArchiveAsync(baseline.ToArchive(), setup.Token, asWorkload: true);
                }
                var bridges = new List<McpBridge>();
                if (servers.Length > 0)
                {
                    report["stage"] = "McpSetup";
                    events?.Report(new(RunEventKind.Stage, "McpSetup"));
                    var state = mcpState ?? baseline
                        ?? throw new ComparisonBlockedException("Local MCP servers need the Task's prepared starting state.");
                    var mcpReport = new JsonObject();
                    report["mcp"] = mcpReport;
                    foreach (var server in servers)
                    {
                        var (bridge, evidenceItem) = await StartMcpAsync(task, server, state, ledger, evidence, workloads, setup.Token);
                        bridges.Add(bridge);
                        mcpReport[server.Name] = evidenceItem;
                    }
                    admitted?.Invoke(bridges);
                }
                events?.Report(new(RunEventKind.Stage, "AgentSetup"));
                await SdkRuntimeGate.VerifyComparisonSessionAsync(paths, agent, executor, credential, model, evidence,
                    report, ledger, setup.Token, submit, catalog, runTimeout, events, toolStop, configuration, bridges);
                if (capture is not null)
                {
                    await capture(executor, evidence, token);
                }
            }
            catch (Exception exception)
            {
                // Recorded before cleanup, so a later release failure cannot hide where and how the session failed.
                report["failure"] = new JsonObject
                {
                    ["stage"] = report["stage"]?.GetValue<string>(), ["type"] = exception.GetType().Name
                };
                if (exception.Data[MxcRoles.ReleaseFailureKey] is string release)
                {
                    RecordRelease(report, release);
                }
                throw;
            }
            finally
            {
                if (executor is not null || workloads.Count > 0)
                {
                    events?.Report(new(RunEventKind.Stage, "Release"));
                }
                var unreported = ReleaseRoles(workloads.Prepend(executor).OfType<MxcExecutor>(), report);
                if (unreported is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(unreported);
                }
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

    internal static readonly TimeSpan McpSetupBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Starts one local MCP server's workload: a token-free, network-denied role from the Task image with the prepared
    /// starting state seeded read-only and root-owned. The workload's isolation and network boundary are verified before
    /// the server is listed through the bridge. The role is added to <paramref name="workloads"/> as soon as it exists so
    /// the caller always releases it.
    /// </summary>
    internal static async Task<(McpBridge Bridge, JsonObject Evidence)> StartMcpAsync(PreparedImage task, McpServerSettings server,
        ComparisonSnapshot state, RunLedger ledger, EvidenceStore evidence, List<MxcExecutor> workloads, CancellationToken token)
    {
        var workload = await MxcExecutor.ProvisionAsync(task, MxcRoles.DeniedNetwork, token, workspaceOwner: "0:0",
            ledger: ledger, role: $"mcp-{server.Name}");
        workloads.Add(workload);
        string privilege = await IsolationChecks.VerifyExecutorAsync(workload, token);
        var network = await SdkRuntimeGate.VerifyTaskNetworkAsync(workload, token);
        await workload.SeedArchiveAsync(state.ToArchive(), token, asWorkload: false);
        var bridge = new McpBridge(server, (commandLine, standardInput, timeout, cancellationToken) =>
            workload.RunToolAsync(commandLine, standardInput, timeout, cancellationToken, requireUtf8: true),
            workload.KillWorkloadAsync, evidence);
        await bridge.ListAsync(token);
        return (bridge, new JsonObject
        {
            ["privilege"] = privilege,
            ["network"] = network,
            ["files"] = "Prepared starting state, root-owned and read-only",
            ["tools"] = new JsonArray([.. bridge.Tools.Select(tool => (JsonNode)tool.ModelName)]),
            ["contract"] = bridge.Contract
        });
    }

    /// <summary>
    /// Releases every role even when one fails; the run ledger keeps any unverified release. Returns the first release
    /// failure to raise, or null when there was none or an earlier failure is already reported.
    /// </summary>
    internal static Exception? ReleaseRoles(IEnumerable<IDisposable> roles, JsonObject report)
    {
        Exception? unreported = null;
        foreach (var role in roles)
        {
            try
            {
                role.Dispose();
            }
            catch (Exception release) when (IsInfrastructure(release))
            {
                // Role diagnostics carry flags only; other failures may name host paths, so only their type is kept.
                RecordRelease(report, release is InvalidOperationException ? release.Message
                    : $"Role release failed ({release.GetType().Name}).");
                if (!report.ContainsKey("failure"))
                {
                    unreported ??= release;
                }
            }
        }
        return unreported;
    }

    /// <summary>Keeps a release diagnostic (role flags only, never a credential) in the session report; always true.</summary>
    internal static bool RecordRelease(JsonObject report, string diagnostic)
    {
        if (report["release"] is not JsonArray releases)
        {
            report["release"] = releases = [];
        }
        releases.Add(diagnostic);
        return true;
    }

    internal static void CompleteSession(RunPaths paths, RunLedger ledger, EvidenceStore evidence, JsonObject report,
        bool retainReport)
    {
        string? cleanupFailure = null;
        if (ledger.HasUnreleasedRoles)
        {
            cleanupFailure = "MXC role release was not verified. Check the outstanding role ledger.";
            if (report["failure"] is JsonObject { } failure)
            {
                cleanupFailure += $" The session failed at {failure["stage"]} ({failure["type"]}).";
            }
            if (report["release"] is JsonArray { Count: > 0 } release)
            {
                cleanupFailure += $" {string.Join(" ", release.Select(item => item?.GetValue<string>()))}";
            }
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
