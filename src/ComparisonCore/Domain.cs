using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace ComparisonCore;

public enum ModelStrategyKind { Fixed, Auto, Fusion }
public enum RunOutcome { InProgress, Finished, Error, TimedOut, Cancelled, Interrupted }
public enum UsageCompleteness { Unavailable, Partial, Complete }

public sealed record ModelStrategy(ModelStrategyKind Kind, string? ModelId);

public sealed record Configuration(
    string Id, ModelStrategy Strategy, ImmutableArray<string> Tools,
    ImmutableArray<string> Permissions, ImmutableArray<string> InitialContext,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<string> DeniedTools = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] TaskNetworkMode TaskNetwork = TaskNetworkMode.Blocked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WebTools = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<McpServerSettings> McpServers = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdvancedSdkSettings? Advanced = null)
{
    [JsonIgnore]
    public bool CanEdit => !Tools.IsDefault && Tools.Any(tool => tool is "bash" or "create" or "edit"
        && (DeniedTools.IsDefault || !DeniedTools.Contains(tool)));
}

/// <summary>
/// Task network policy for the workload that runs the agent's tools. Blocked is the default; the others are offered only
/// when the runtime adapter can enforce them. Model inference is not Task network access.
/// </summary>
public enum TaskNetworkMode { Blocked, Allowlisted, Unrestricted }

/// <summary>
/// A local MCP server started from <paramref name="Command"/> in the Task's environment. Only <paramref name="AllowedTools"/>
/// are offered to the model. <paramref name="Contract"/> is set by the runtime adapter to identify the tool contract it
/// admitted; drafts leave it unset. There is no credential field: MCP settings never carry secrets.
/// </summary>
public sealed record McpServerSettings(string Name, ImmutableArray<string> Command, ImmutableArray<string> AllowedTools,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Contract = null);

/// <summary>How the runtime adapter supports one Configuration option; anything not Verified is marked as such.</summary>
public enum ControlSupport { Verified, Experimental, Unverified, Unsupported }

/// <summary>A Configuration option and its support; <paramref name="Tool"/> identifies a tool control, Name is display text.</summary>
public sealed record ConfigurationControl(string Name, ControlSupport Support, string Note, string? Tool = null,
    AdvancedSdkOption? Option = null);

/// <summary>A warning shown with the Run review before launch.</summary>
public sealed record LaunchWarning(string ConfigurationId, string Message);

public sealed record AcceptanceCheck(string Id, string Command, bool Withheld = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<string> Arguments = default);

public sealed record TaskDefinition(
    string Id, string StartingCommit, string Prompt, string PreparedEnvironment,
    TimeSpan RunTimeout, TimeSpan EvaluationTimeout, ImmutableArray<AcceptanceCheck> Checks,
    string? RepositoryPath = null, string? BaselineIdentity = null, string? AgentEnvironment = null,
    string? SetupCommand = null, string? PreparedState = null);

public sealed record Comparison(
    Guid Id, ImmutableArray<TaskDefinition> Tasks, ImmutableArray<Configuration> Configurations, int Repetitions,
    bool RequiresPreflight = false)
{
    [JsonIgnore]
    public int PlannedRunCount => checked(Tasks.Length * Configurations.Length * Repetitions);

    /// <summary>
    /// Configurations that cannot change the project (their Runs evaluate it unchanged), and Configurations that permit an
    /// optional external path.
    /// </summary>
    [JsonIgnore]
    public ImmutableArray<LaunchWarning> LaunchWarnings => [.. Configurations.Where(configuration => !configuration.CanEdit)
        .Select(configuration => new LaunchWarning(configuration.Id, $"Configuration '{configuration.Id}' has no editing "
            + "mechanism. Its response is retained and the unchanged project is evaluated; generated text is never applied as a patch."))
        .Concat(Configurations.Select(configuration => (configuration.Id, Paths: ExternalPaths(configuration)))
            .Where(item => item.Paths.Length > 0)
            .Select(item => new LaunchWarning(item.Id, $"Configuration '{item.Id}' permits {string.Join(", ", item.Paths)}. "
                + "Permitted services can provide external information, which may be sent to the model provider, or cause "
                + "external side effects. The agent's model inference goes only through the app's guard and is not Task network access.")))];

    private static string[] ExternalPaths(Configuration configuration) =>
    [
        .. (configuration.McpServers.IsDefault ? [] : configuration.McpServers).Select(server => $"MCP server {server.Name}"),
        .. configuration.WebTools ? new[] { "web tools" } : [],
        .. configuration.TaskNetwork != TaskNetworkMode.Blocked ? new[] { $"{configuration.TaskNetwork} Task networking" } : []
    ];
}

/// <summary>CPU and memory are recorded as requested; a backend that cannot enforce them must refuse launch.</summary>
public sealed record TaskLimits(TimeSpan RunTimeout, int? CpuCount = null, int? MemoryMiB = null)
{
    public static readonly TimeSpan DefaultRunTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MinRunTimeout = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxRunTimeout = TimeSpan.FromMinutes(60);

    public static bool IsSupportedRunTimeout(TimeSpan timeout) => timeout >= MinRunTimeout && timeout <= MaxRunTimeout;
}

/// <summary>Reusable Task inputs. <paramref name="Packages"/> is the app-owned image recipe, not an image reference.</summary>
public sealed record TaskDraft(string RepositoryPath, string Commit, string Prompt, string Packages, string SetupCommand,
    string AcceptanceCommand, ImmutableArray<string> AcceptanceArguments, TaskLimits Limits, bool WithholdCheck = false);

/// <summary>
/// A Model strategy offered by the runtime for the signed-in account, or the reason it cannot be selected.
/// <paramref name="ReasoningEfforts"/> are the efforts the runtime lists for the model and can set for a session.
/// </summary>
public sealed record StrategyAvailability(ModelStrategy Strategy, string Name, bool Available, string? Reason = null,
    ImmutableArray<string> ReasoningEfforts = default)
{
    public ImmutableArray<string> ReasoningEfforts { get; init; } = ReasoningEfforts.IsDefault ? [] : ReasoningEfforts;
}

/// <summary>Omitted tool availability uses runtime defaults; an explicit empty list exposes no tools.</summary>
public sealed record ConfigurationDraft(string Name, ModelStrategy Strategy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<string> AvailableTools = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<string> DeniedTools = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] TaskNetworkMode TaskNetwork = TaskNetworkMode.Blocked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WebTools = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<McpServerSettings> McpServers = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdvancedSdkSettings? Advanced = null)
{
    public IEnumerable<string?> SettingsText() => new[] { Name, Strategy.ModelId, ReasoningEffort, Advanced?.Instructions }
        .Concat(AvailableTools.IsDefault ? [] : AvailableTools)
        .Concat(DeniedTools.IsDefault ? [] : DeniedTools)
        .Concat(McpServers.IsDefault ? [] : McpServers.OfType<McpServerSettings>().SelectMany(server => new[] { server.Name, server.Contract }
            .Concat(server.Command.IsDefault ? [] : server.Command)
            .Concat(server.AllowedTools.IsDefault ? [] : server.AllowedTools)));
}

public sealed record SavedConfiguration(Guid Id, ConfigurationDraft Draft, DateTimeOffset SavedAt);

/// <summary>
/// One Comparison review: each Task and Configuration gets <paramref name="Repetitions"/> Runs, each from that Task's
/// prepared starting state. <paramref name="OtherTasks"/> are saved Task IDs prepared again and included with the
/// edited Task. <paramref name="RetainedState"/> is set by the workflow when a saved Task is prepared again with
/// unchanged inputs, so preflight reuses that prepared starting state instead of running setup again.
/// </summary>
public sealed record ComparisonDraft(TaskDraft Task, ImmutableArray<ConfigurationDraft> Configurations,
    string? RetainedState = null, int Repetitions = 3, ImmutableArray<Guid> OtherTasks = default);

public enum PreparationStatus { Ready, SetupFailed, EvaluatorUnavailable, Blocked }

/// <summary>
/// Task preparation evidence. A Ready preparation has a runnable baseline; its exit code may be nonzero when the
/// check fails on the starting commit. EvaluatorUnavailable means the check itself could not run.
/// </summary>
public sealed record TaskPreparation(PreparationStatus Status, string? Diagnostic = null, string? StartingCommit = null,
    string? Environment = null, string? PreparedState = null, int? SetupExitCode = null, int? BaselineExitCode = null);

public sealed record SavedTask(Guid Id, TaskDraft Draft, TaskPreparation Preparation, DateTimeOffset PreparedAt);

/// <summary>The prepared Task and the effective Configurations, in the draft's order and with its names as IDs.</summary>
public sealed record PreparedComparison(TaskDefinition Task, ImmutableArray<Configuration> Configurations,
    TaskPreparation? Preparation = null);

public interface IComparisonPreflight
{
    // Discovery and preflight may prepare a Task and evaluate its baseline but never submit a model request.
    Task<ImmutableArray<StrategyAvailability>> DiscoverStrategiesAsync(CancellationToken cancellationToken);
    Task<PreparedComparison> PrepareAsync(ComparisonDraft draft, CancellationToken cancellationToken);
    Task RevalidateAsync(PreparedComparison comparison, CancellationToken cancellationToken);

    /// <summary>True when <paramref name="value"/> contains the configured credential and must not be persisted.</summary>
    bool ContainsCredential(string? value) => false;

    /// <summary>The Configuration options this runtime offers, each marked with how it is enforced.</summary>
    ImmutableArray<ConfigurationControl> DescribeControls();
}

public class ComparisonBlockedException(string message) : InvalidOperationException(message);

/// <summary>Refuses a draft that must not be persisted, such as one containing the configured credential.</summary>
public sealed class UnsafeDraftException(string message) : ComparisonBlockedException(message);

/// <summary>Refuses a Run review while retaining what Task preparation established.</summary>
public sealed class TaskPreparationException(TaskPreparation preparation, string? message = null)
    : ComparisonBlockedException(message ?? preparation.Diagnostic ?? $"Task preparation ended as {preparation.Status}.")
{
    public TaskPreparation Preparation { get; } = preparation;
}

public enum CleanupStatus { Verified, Unverified }

public sealed record UsageAttribution(
    string? ModelId = null, string? AgentId = null, long? InputTokens = null, long? OutputTokens = null,
    long? CacheReadTokens = null, long? CacheWriteTokens = null, long? ReasoningTokens = null)
{
    internal bool HasTokenCounts => InputTokens is not null || OutputTokens is not null
        || CacheReadTokens is not null || CacheWriteTokens is not null || ReasoningTokens is not null;
}

public sealed record ReportedUsage(
    long? InputTokens = null, long? OutputTokens = null, long? CacheReadTokens = null,
    long? CacheWriteTokens = null, long? ReasoningTokens = null, bool IsPartial = false,
    ImmutableArray<UsageAttribution>? Attribution = null)
{
    [JsonIgnore]
    public long? TotalTokens => InputTokens is >= 0 and long input && OutputTokens is >= 0 and long output
        && output <= long.MaxValue - input ? input + output : null;

    [JsonIgnore]
    public UsageCompleteness Completeness =>
        InputTokens is null && OutputTokens is null && CacheReadTokens is null
            && CacheWriteTokens is null && ReasoningTokens is null
            && !(Attribution is { IsDefaultOrEmpty: false } entries && entries.Any(entry => entry?.HasTokenCounts == true))
            ? UsageCompleteness.Unavailable
            : IsPartial || TotalTokens is null ? UsageCompleteness.Partial : UsageCompleteness.Complete;

    internal ReportedUsage WithoutInvalidCounts()
    {
        var counts = this with
        {
            InputTokens = Nonnegative(InputTokens), OutputTokens = Nonnegative(OutputTokens),
            CacheReadTokens = Nonnegative(CacheReadTokens), CacheWriteTokens = Nonnegative(CacheWriteTokens),
            ReasoningTokens = Nonnegative(ReasoningTokens)
        };
        bool partial = counts != this;
        if (Attribution is { IsDefaultOrEmpty: false } entries)
        {
            counts = counts with
            {
                Attribution = [.. entries.Select(entry => entry with
                {
                    InputTokens = Nonnegative(entry.InputTokens), OutputTokens = Nonnegative(entry.OutputTokens),
                    CacheReadTokens = Nonnegative(entry.CacheReadTokens), CacheWriteTokens = Nonnegative(entry.CacheWriteTokens),
                    ReasoningTokens = Nonnegative(entry.ReasoningTokens)
                })]
            };
            partial |= !entries.SequenceEqual(counts.Attribution.GetValueOrDefault());
        }
        return counts with { IsPartial = IsPartial || partial };
    }

    private static long? Nonnegative(long? count) => count < 0 ? null : count;
}

/// <summary>
/// Independent measurements. The executor supplies agent, API, and first-token timings; agent elapsed excludes setup and
/// Evaluation. The workflow measures Evaluation elapsed only when Evaluation ran.
/// </summary>
public sealed record RunTiming(
    TimeSpan? AgentElapsed = null, TimeSpan? ApiDuration = null, TimeSpan? FirstTokenLatency = null,
    TimeSpan? EvaluationElapsed = null);

/// <summary>An attributable runtime usage quantity, not a monetary estimate.</summary>
public sealed record ReportedRuntimeUsage
{
    public ReportedRuntimeUsage(decimal quantity, string unit, bool? isPartial = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unit);
        Quantity = quantity;
        Unit = unit;
        IsPartial = isPartial;
    }

    public decimal Quantity { get; }
    public string Unit { get; }
    public bool? IsPartial { get; }
}

/// <summary>
/// Underlying models the service reported for a Run's usage. Unavailable means no model was disclosed; Partial means some
/// usage or routing was not attributed to a model. Complete requires complete usage whose every reported token total is
/// fully covered by model-attributed entries, and every model the runtime reported among them. IDs are never taken from
/// the requested strategy.
/// </summary>
public sealed record ModelAttribution(ImmutableArray<string> ModelIds, UsageCompleteness Completeness)
{
    internal static ModelAttribution From(ReportedUsage? usage, ImmutableArray<string> reported = default)
    {
        var entries = usage?.Attribution is { IsDefaultOrEmpty: false } attributed ? attributed : [];
        var reportedIds = (reported.IsDefault ? [] : reported).Where(id => !string.IsNullOrWhiteSpace(id));
        var attributedIds = entries.Select(entry => entry.ModelId).OfType<string>()
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        ImmutableArray<string> ids = [.. attributedIds.Concat(reportedIds).Distinct(StringComparer.Ordinal)];
        bool complete = usage is { Completeness: UsageCompleteness.Complete } && !entries.IsEmpty
            && entries.All(entry => !string.IsNullOrWhiteSpace(entry.ModelId))
            && Covers(usage.InputTokens, entries.Select(entry => entry.InputTokens))
            && Covers(usage.OutputTokens, entries.Select(entry => entry.OutputTokens))
            && Covers(usage.CacheReadTokens, entries.Select(entry => entry.CacheReadTokens))
            && Covers(usage.CacheWriteTokens, entries.Select(entry => entry.CacheWriteTokens))
            && Covers(usage.ReasoningTokens, entries.Select(entry => entry.ReasoningTokens))
            && ids.Length == attributedIds.Length;
        return new(ids, ids.IsEmpty ? UsageCompleteness.Unavailable
            : complete ? UsageCompleteness.Complete : UsageCompleteness.Partial);
    }

    private static bool Covers(long? total, IEnumerable<long?> attributed)
    {
        var values = attributed.ToArray();
        return total is null
            ? values.All(value => value is null)
            : values.All(value => value is >= 0) && values.Sum(value => (decimal)value!.Value) == total;
    }
}

public sealed record Run(
    Guid Id, Guid ComparisonId, int Sequence, int Repetition, string TaskId, string ConfigurationId,
    RunOutcome Outcome, RunOutcome? AgentOutcome = null, ReportedUsage? Usage = null, EvaluationResult? Evaluation = null,
    RunTiming? Timing = null, string? HumanReview = null, ReportedRuntimeUsage? RuntimeUsage = null,
    CleanupStatus? Cleanup = null, string? Diagnostic = null, string? CandidateIdentity = null,
    ModelStrategy? RequestedStrategy = null, ModelAttribution? Models = null);

public sealed record ExecutionRequest(
    Guid RunId, string StartingCommit, string Prompt, string PreparedEnvironment, TimeSpan Timeout,
    Configuration Configuration, string? RepositoryPath = null, string? BaselineIdentity = null, string? AgentEnvironment = null,
    string? PreparedState = null, IProgress<ExecutionEvent>? Events = null);

public enum RunEventKind { Started, Stage, ToolStarted, ToolCompleted, ToolFailed, Session, Evaluating, Ended, PermissionDenied }

/// <summary>
/// An execution event an executor reports while a Run is active. <paramref name="Name"/> is an identifier such as a stage,
/// host tool or SDK event type; anything else (free text, or a value containing the configured credential) is dropped.
/// </summary>
public sealed record ExecutionEvent(RunEventKind Kind, string? Name = null);

/// <summary>A persisted, typed event of one Run, in arrival order.</summary>
public sealed record RunEvent(Guid RunId, int Sequence, DateTimeOffset Time, RunEventKind Kind, string? Name = null);

public sealed record RunArtifacts(string? CodePatch = null, string? Transcript = null);
public sealed record ExecutionResult(
    RunOutcome Outcome, ReportedUsage? Usage = null, RunArtifacts? Artifacts = null, RunTiming? Timing = null,
    ReportedRuntimeUsage? RuntimeUsage = null, CleanupStatus? Cleanup = null, string? Diagnostic = null,
    string? CandidateIdentity = null, ReadOnlyMemory<byte>? CandidateArchive = null,
    ImmutableArray<string> ReportedModels = default);

// Adapters use this for an expected infrastructure failure with a user-safe diagnostic.
public sealed class RunInfrastructureException(string message, CleanupStatus? cleanup = null) : InvalidOperationException(message)
{
    public CleanupStatus? Cleanup { get; } = cleanup;
}

public interface IRunExecutor
{
    void DeleteRetainedEvidence(Guid runId) { }

    // Every request starts an independent workspace and conversation at the declared snapshot.
    Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken);

    // Reads only retained telemetry for an interrupted Run; never dispatches work.
    ExecutionResult? RecoverTelemetry(Guid runId) => null;
}

public sealed record EvaluationRequest(Guid RunId, TaskDefinition Task, string? CodePatch, string? CandidateIdentity = null,
    ReadOnlyMemory<byte>? CandidateArchive = null);

public interface IRunEvaluator
{
    // Cancellation surfaces as OperationCanceledException only after the Evaluation's roles are verified released;
    // otherwise the evaluator throws RunInfrastructureException with an unverified cleanup.
    Task<IReadOnlyList<CommandReport>> EvaluateAsync(EvaluationRequest request, CancellationToken cancellationToken);
}
