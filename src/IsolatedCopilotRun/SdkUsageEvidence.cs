using System.Text.Json;
using ComparisonCore;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

internal sealed class SdkUsageEvidence(EvidenceStore evidence, string? expectedModel = null, bool retainRaw = true)
{
    internal const string ComparisonJournal = "comparison-usage-events.jsonl";

    private readonly Lock _gate = new();
    private string? _failureKind;
    private bool _matchingModel;
    private bool _contradictedModel;
    private int _modelCalls;
    private readonly HashSet<Guid> _retainedEvents = [];
    private readonly List<(UsageAttribution Tokens, long? NanoAiu, long? DurationTicks, long? FirstTokenTicks)> _reported = [];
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
        if (retainRaw && sessionEvent is AssistantTurnEndEvent { Data.Model: { Length: > 0 } turnModel })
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
        if (sessionEvent is not (AssistantUsageEvent or SessionAutoModeResolvedEvent or SessionUsageCheckpointEvent
            or AssistantTurnEndEvent { Data.Model: { Length: > 0 } }))
#pragma warning restore MCPSDK001
        {
            return;
        }

        using (_gate.EnterScope())
        {
            try
            {
                _modelCalls += sessionEvent is AssistantUsageEvent ? 1 : 0;
                if (retainRaw || !_retainedEvents.Contains(sessionEvent.Id))
                {
                    string journal = retainRaw ? "usage.jsonl" : ComparisonJournal;
                    string json = sessionEvent.ToJson();
                    VerifyJson(journal, json, evidence.ContainsSecret);
                    evidence.AppendLine(journal, json);
                    if (!retainRaw)
                    {
                        CollectComparisonEvent(sessionEvent);
                    }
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

    private void CollectComparisonEvent(SessionEvent sessionEvent)
    {
        if (!_retainedEvents.Add(sessionEvent.Id))
        {
            return;
        }
        if (sessionEvent is AssistantUsageEvent { Data: var data } usage)
        {
            var tokens = new UsageAttribution(data.Model, usage.AgentId, Count(data.InputTokens), Count(data.OutputTokens),
                Count(data.CacheReadTokens), Count(data.CacheWriteTokens), Count(data.ReasoningTokens));
            _reported.Add((tokens, Count(data.CopilotUsage?.TotalNanoAiu), Ticks(data.Duration), Ticks(data.TimeToFirstToken)));
        }
        else if (sessionEvent is SessionUsageCheckpointEvent { AgentId: null } checkpoint
            && Count(checkpoint.Data.TotalNanoAiu) is long nanoAiu)
        {
            _checkpointNanoAiu = nanoAiu;
        }
        else if (sessionEvent is AssistantTurnEndEvent { Data.Model: { Length: > 0 } model }
            && !_turnModels.Contains(model, StringComparer.Ordinal))
        {
            _turnModels.Add(model);
        }
    }

    internal static ExecutionResult? ReadComparisonJournal(string directory, Func<string, bool> containsCredential)
    {
        SdkUsageEvidence? usage = null;
        var result = new ExecutionResult(RunOutcome.Interrupted);
        try
        {
            using var reader = File.OpenText(Path.Combine(directory, ComparisonJournal));
            usage = new(new EvidenceStore(directory), retainRaw: false);
            while (reader.ReadLine() is { } line)
            {
                VerifyJson(ComparisonJournal, line, containsCredential);
                usage.CollectComparisonEvent(SessionEvent.FromJson(line));
            }
        }
        catch (IOException exception) when (usage is null && exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecretLeakException
            or JsonException or NotSupportedException or ArgumentException)
        {
            result = result with { Diagnostic = $"Saved usage evidence could not be fully recovered ({exception.GetType().Name})." };
        }
        return usage?.WithTelemetry(result) ?? result;
    }

    private static void VerifyJson(string journal, string json, Func<string, bool> containsSecret)
    {
        using var document = JsonDocument.Parse(json);
        if (HasSecret(document.RootElement))
        {
            throw new SecretLeakException(journal);
        }

        bool HasSecret(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().Any(item => containsSecret(item.Name) || HasSecret(item.Value)),
            JsonValueKind.Array => element.EnumerateArray().Any(HasSecret),
            JsonValueKind.String => containsSecret(element.GetString()!),
            _ => false
        };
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

    internal ExecutionResult WithTelemetry(ExecutionResult result) => result with
    {
        Usage = ReportedCounts(),
        RuntimeUsage = ReportedUnits(),
        ReportedModels = ReportedModels(),
        Timing = ReportedTiming(result.Timing)
    };

    private RunTiming? ReportedTiming(RunTiming? measured)
    {
        using (_gate.EnterScope())
        {
            long? duration = _reported.Count == 0 ? null : Sum(_reported.Select(value => value.DurationTicks));
            long? firstToken = _reported.Count == 1 ? _reported[0].FirstTokenTicks : null;
            return duration is null && firstToken is null ? measured : new(measured?.AgentElapsed,
                duration is long apiTicks ? TimeSpan.FromTicks(apiTicks) : null,
                firstToken is long firstTicks ? TimeSpan.FromTicks(firstTicks) : null);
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
            var tokens = _reported.Select(value => value.Tokens);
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
            long? nanoAiu = _reported.Count == 0 ? null : Sum(_reported.Select(value => value.NanoAiu));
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

    private static long? Ticks(TimeSpan? duration) => duration?.Ticks is long ticks and >= 0 ? ticks : null;
}
