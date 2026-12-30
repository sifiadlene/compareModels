using System.Text.Json;
using ComparisonCore;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

internal sealed class SdkUsageEvidence(EvidenceStore evidence, string? expectedModel = null, bool retainRaw = true)
{
    private readonly Lock _gate = new();
    private string? _failureKind;
    private bool _matchingModel;
    private bool _contradictedModel;
    private int _modelCalls;
    private readonly Dictionary<Guid, (UsageAttribution Tokens, long? NanoAiu)> _reported = [];
    private long? _checkpointNanoAiu;
    private readonly List<string> _turnModels = [];

    /// <summary>Receives the type of each turn, message, abort and error event; set once a Run submits its prompt.</summary>
    public IProgress<ExecutionEvent>? Events { get; set; }

    public void Record(SessionEvent sessionEvent)
    {
        if (sessionEvent is AssistantTurnStartEvent or AssistantTurnEndEvent or AssistantMessageEvent or AbortEvent
            or SessionErrorEvent or ModelCallFailureEvent)
        {
            Events?.Report(new(RunEventKind.Session, sessionEvent.Type));
        }
        if (sessionEvent is AssistantTurnEndEvent { Data.Model: { Length: > 0 } turnModel })
        {
            using (_gate.EnterScope())
            {
                // Runtime-supplied text: a value containing a registered secret is never kept and fails the attempt.
                if (evidence.ContainsSecret(turnModel))
                {
                    _failureKind ??= nameof(SecretLeakException);
                }
                else if (!_turnModels.Contains(turnModel, StringComparer.Ordinal))
                {
                    _turnModels.Add(turnModel);
                }
            }
            return;
        }
#pragma warning disable MCPSDK001 // The pinned SDK's Auto resolution event is evaluation-only.
        if (sessionEvent is not (AssistantUsageEvent or SessionAutoModeResolvedEvent or SessionUsageCheckpointEvent))
#pragma warning restore MCPSDK001
        {
            return;
        }

        using (_gate.EnterScope())
        {
            try
            {
                _modelCalls += sessionEvent is AssistantUsageEvent ? 1 : 0;
                if (retainRaw)
                {
                    evidence.AppendLine("usage.jsonl", sessionEvent.ToJson());
                }
                else if (sessionEvent is AssistantUsageEvent { Data: var data } usage
                    && (data.Model is null || !evidence.ContainsSecret(data.Model))
                    && (usage.AgentId is null || !evidence.ContainsSecret(usage.AgentId)))
                {
                    var tokens = new UsageAttribution(data.Model, usage.AgentId, Count(data.InputTokens), Count(data.OutputTokens),
                        Count(data.CacheReadTokens), Count(data.CacheWriteTokens), Count(data.ReasoningTokens));
                    long? nanoAiu = Count(data.CopilotUsage?.TotalNanoAiu);
                    if (_reported.TryAdd(usage.Id, (tokens, nanoAiu)))
                    {
                        evidence.AppendLine("comparison-usage.jsonl", JsonSerializer.Serialize(new { usage.Id, Tokens = tokens, NanoAiu = nanoAiu }));
                    }
                }
                else if (sessionEvent is SessionUsageCheckpointEvent { AgentId: null } checkpoint
                    && Count(checkpoint.Data.TotalNanoAiu) is long nanoAiu)
                {
                    _checkpointNanoAiu = nanoAiu;
                    evidence.AppendLine("comparison-usage.jsonl", JsonSerializer.Serialize(new { checkpoint.Id, CheckpointNanoAiu = nanoAiu }));
                }
                if (expectedModel is not null)
                {
                    if (sessionEvent is AssistantUsageEvent { Data.Model: { Length: > 0 } model })
                    {
                        _matchingModel |= model == expectedModel;
                        _contradictedModel |= model != expectedModel;
                    }
#pragma warning disable MCPSDK001
                    _contradictedModel |= sessionEvent is SessionAutoModeResolvedEvent;
#pragma warning restore MCPSDK001
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                SecretLeakException or JsonException or NotSupportedException or ArgumentException)
            {
                // The SDK logs callback exceptions instead of propagating them to the session owner.
                _failureKind ??= exception.GetType().Name;
            }
        }
    }

    public void ThrowIfFailed()
    {
        using (_gate.EnterScope())
        {
            if (_failureKind is not null)
            {
                throw new InvalidOperationException($"SDK usage evidence could not be recorded ({_failureKind}).");
            }
        }
    }

    /// <summary>The number of model-call usage events observed, whether or not they could be recorded.</summary>
    internal int ModelCalls
    {
        get
        {
            using (_gate.EnterScope())
            {
                return _modelCalls;
            }
        }
    }

    internal (bool Matched, bool Contradicted) ModelObservation()
    {
        using (_gate.EnterScope())
        {
            return (_matchingModel, _contradictedModel);
        }
    }

    /// <summary>Distinct model IDs the runtime reported at turn end, collected as events arrive; never secret-bearing.</summary>
    internal System.Collections.Immutable.ImmutableArray<string> ReportedModels()
    {
        using (_gate.EnterScope())
        {
            return [.. _turnModels];
        }
    }

    internal ReportedUsage? ReportedCounts()
    {
        using (_gate.EnterScope())
        {
            if (_reported.Count == 0)
            {
                return null;
            }
            var tokens = _reported.Values.Select(value => value.Tokens);
            var total = Aggregate(null, null, tokens);
            return new(total.InputTokens, total.OutputTokens, total.CacheReadTokens, total.CacheWriteTokens, total.ReasoningTokens,
                IsPartial: true, Attribution: [.. tokens.GroupBy(value => (value.ModelId, value.AgentId))
                    .Select(group => Aggregate(group.Key.ModelId, group.Key.AgentId, group))]);
        }
    }

    internal ReportedRuntimeUsage? ReportedUnits()
    {
        using (_gate.EnterScope())
        {
            long? nanoAiu = _reported.Count == 0 ? null : Sum(_reported.Values.Select(value => value.NanoAiu));
            return (_checkpointNanoAiu ?? nanoAiu) is long quantity ? new(quantity, "nano-AIU", isPartial: true) : null;
        }
    }

    private static UsageAttribution Aggregate(string? model, string? agent, IEnumerable<UsageAttribution> values)
    {
        var reported = values.ToArray();
        return new(model, agent, Sum(reported.Select(value => value.InputTokens)), Sum(reported.Select(value => value.OutputTokens)),
            Sum(reported.Select(value => value.CacheReadTokens)), Sum(reported.Select(value => value.CacheWriteTokens)),
            Sum(reported.Select(value => value.ReasoningTokens)));
    }

    private static long? Sum(IEnumerable<long?> values)
    {
        long total = 0;
        foreach (long? value in values)
        {
            if (value is not long count || count > long.MaxValue - total)
            {
                return null;
            }
            total += count;
        }
        return total;
    }

    private static long? Count(double? value) => value is double count
        && count >= 0 && count < long.MaxValue && Math.Truncate(count) == count ? (long)count : null;
}
