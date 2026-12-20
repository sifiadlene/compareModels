using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace ComparisonCore;

public enum ModelStrategyKind { Fixed, Auto, Fusion }
public enum RunOutcome { InProgress, Finished, Error, TimedOut, Cancelled, Interrupted }
public enum UsageCompleteness { Unavailable, Partial, Complete }

public sealed record ModelStrategy(ModelStrategyKind Kind, string? ModelId);

public sealed record Configuration(
    string Id, ModelStrategy Strategy, ImmutableArray<string> Tools,
    ImmutableArray<string> Permissions, ImmutableArray<string> InitialContext);

public sealed record AcceptanceCheck(string Id, string Command, bool Withheld = false);

public sealed record TaskDefinition(
    string Id, string StartingCommit, string Prompt, string PreparedEnvironment,
    TimeSpan RunTimeout, TimeSpan EvaluationTimeout, ImmutableArray<AcceptanceCheck> Checks);

public sealed record Comparison(
    Guid Id, ImmutableArray<TaskDefinition> Tasks, ImmutableArray<Configuration> Configurations, int Repetitions)
{
    [JsonIgnore]
    public int PlannedRunCount => checked(Tasks.Length * Configurations.Length * Repetitions);
}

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
    public long? TotalTokens => checked(InputTokens + OutputTokens);

    [JsonIgnore]
    public UsageCompleteness Completeness =>
        InputTokens is null && OutputTokens is null && CacheReadTokens is null
            && CacheWriteTokens is null && ReasoningTokens is null
            && !(Attribution is { IsDefaultOrEmpty: false } entries && entries.Any(entry => entry.HasTokenCounts))
            ? UsageCompleteness.Unavailable
            : IsPartial || TotalTokens is null ? UsageCompleteness.Partial : UsageCompleteness.Complete;
}

/// <summary>Independent measurements supplied by the executor; agent elapsed excludes setup and Evaluation.</summary>
public sealed record RunTiming(
    TimeSpan? AgentElapsed = null, TimeSpan? ApiDuration = null, TimeSpan? FirstTokenLatency = null);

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

public sealed record Run(
    Guid Id, Guid ComparisonId, int Sequence, int Repetition, string TaskId, string ConfigurationId,
    RunOutcome Outcome, RunOutcome? AgentOutcome = null, ReportedUsage? Usage = null, EvaluationResult? Evaluation = null,
    RunTiming? Timing = null, string? HumanReview = null, ReportedRuntimeUsage? RuntimeUsage = null);

public sealed record ExecutionRequest(
    Guid RunId, string StartingCommit, string Prompt, string PreparedEnvironment, TimeSpan Timeout,
    Configuration Configuration);

public sealed record RunArtifacts(string? CodePatch = null, string? Transcript = null);
public sealed record ExecutionResult(
    RunOutcome Outcome, ReportedUsage? Usage = null, RunArtifacts? Artifacts = null, RunTiming? Timing = null,
    ReportedRuntimeUsage? RuntimeUsage = null);

public interface IRunExecutor
{
    // Every request starts an independent workspace and conversation at the declared snapshot.
    Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken);
}

public sealed record EvaluationRequest(Guid RunId, TaskDefinition Task, string? CodePatch);

public interface IRunEvaluator
{
    Task<IReadOnlyList<CommandReport>> EvaluateAsync(EvaluationRequest request, CancellationToken cancellationToken);
}
