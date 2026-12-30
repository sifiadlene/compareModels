using System.Text.Json;
using Microsoft.Copilot;
using Xunit;

namespace IsolatedCopilotRun.Tests;

public sealed class SdkUsageEvidenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sdk-usage-{Guid.NewGuid():N}");
    private string? _recoveryRoot;

    [Fact]
    public void RunEvents_ReceiveOnlyTurnAbortAndErrorTypes()
    {
        var events = new List<ComparisonCore.ExecutionEvent>();
        var usage = new SdkUsageEvidence(new EvidenceStore(_root), "fixed", retainRaw: false)
        {
            Events = new Progress(events.Add)
        };

        usage.Record(CreateEvent("assistant.turn_start", """{"turnId":"1"}"""));
        usage.Record(CreateEvent("assistant.usage", """{"model":"fixed","inputTokens":1}"""));
        usage.Record(CreateEvent("session.idle", "{}"));
        usage.Record(CreateEvent("abort", """{"reason":"user"}"""));

        Assert.Equal([new(ComparisonCore.RunEventKind.Session, "assistant.turn_start"),
            new(ComparisonCore.RunEventKind.Session, "abort")], events);
    }

    private sealed class Progress(Action<ComparisonCore.ExecutionEvent> report) : IProgress<ComparisonCore.ExecutionEvent>
    {
        public void Report(ComparisonCore.ExecutionEvent value) => report(value);
    }

    [Fact]
    public void LiveCallback_RetainsReportedValuesWithoutInventingMissingCounts()
    {
        var evidence = new EvidenceStore(_root);
        var usage = new SdkUsageEvidence(evidence);
        var onEvent = Assert.IsType<Action<SessionEvent>>(SdkRuntimeGate.CreateSessionOptions(evidence, usage, []).Events?.OnEvent);
        string path = Path.Combine(_root, "usage.jsonl");
        var events = new[]
        {
            CreateEvent("assistant.usage", """{"model":"synthetic","inputTokens":0,"cost":0}"""),
            CreateEvent("session.auto_mode_resolved", """{"chosenModel":"synthetic","confidence":0}"""),
            CreateEvent("session.usage_checkpoint", """{"totalNanoAiu":0}""")
        };
        var expected = events.Select(sessionEvent => sessionEvent.ToJson()).ToArray();

        onEvent(CreateEvent("session.idle", "{}"));
        Assert.False(File.Exists(path));
        foreach (var sessionEvent in events)
        {
            onEvent(sessionEvent);
        }

        usage.ThrowIfFailed();
        var lines = File.ReadAllLines(path);
        Assert.Equal(expected, lines);
        using var call = JsonDocument.Parse(lines[0]);
        Assert.Equal("delegate-1", call.RootElement.GetProperty("agentId").GetString());
        Assert.True(call.RootElement.GetProperty("ephemeral").GetBoolean());
        var callData = call.RootElement.GetProperty("data");
        Assert.Equal(0, callData.GetProperty("inputTokens").GetInt64());
        Assert.Equal(0, callData.GetProperty("cost").GetDouble());
        Assert.False(callData.TryGetProperty("outputTokens", out _));
        using var checkpoint = JsonDocument.Parse(lines[2]);
        Assert.False(checkpoint.RootElement.GetProperty("data").TryGetProperty("totalPremiumRequests", out _));

        var comparison = new SdkUsageEvidence(evidence, "fixed", retainRaw: false);
        Assert.Null(comparison.ReportedCounts());
        Assert.Null(comparison.ReportedUnits());
        var first = CreateEvent("assistant.usage",
            """{"model":"fixed","inputTokens":2,"outputTokens":0,"cost":1,"copilotUsage":{"totalNanoAiu":4}}""");
        comparison.Record(first);
        comparison.Record(first);
        comparison.Record(CreateEvent("assistant.usage", """{"model":"fixed","inputTokens":3,"copilotUsage":{"totalNanoAiu":7}}"""));

        var counts = Assert.IsType<ComparisonCore.ReportedUsage>(comparison.ReportedCounts());
        Assert.True(counts.IsPartial);
        Assert.Equal(5L, counts.InputTokens);
        Assert.Null(counts.OutputTokens);
        var source = Assert.Single(counts.Attribution.GetValueOrDefault());
        Assert.Equal("fixed", source.ModelId);
        Assert.Equal("delegate-1", source.AgentId);
        Assert.Equal(5L, source.InputTokens);
        var units = Assert.IsType<ComparisonCore.ReportedRuntimeUsage>(comparison.ReportedUnits());
        Assert.Equal(11m, units.Quantity);
        Assert.Equal("nano-AIU", units.Unit);
        Assert.Equal(lines, File.ReadAllLines(path));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_root, SdkUsageEvidence.ComparisonJournal)).Length);
    }

    [Theory]
    [InlineData(true, ComparisonCore.RunOutcome.Cancelled)]
    [InlineData(false, ComparisonCore.RunOutcome.Error)]
    public async Task RunStoppedBeforeAdmissionDoesNotInventTelemetry(bool cancelled, ComparisonCore.RunOutcome expected)
    {
        var adapter = new ComparisonRunAdapter(new ComparisonPreflight());
        var request = new ComparisonCore.ExecutionRequest(Guid.NewGuid(), "commit", "prompt", "environment",
            TimeSpan.FromMinutes(1), ComparisonPreflight.Effective("config", new(ComparisonCore.ModelStrategyKind.Fixed, "fixed")));
        var result = await adapter.ExecuteAsync(request, new CancellationToken(cancelled));

        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Usage);
        Assert.Null(result.RuntimeUsage);
        Assert.Null(result.Timing);
        Assert.Null(adapter.RecoverTelemetry(request.RunId));
    }

    [Fact]
    public void ComparisonCallbackReportsIndependentTimingWithoutInventingMultiCallLatency()
    {
        var usage = new SdkUsageEvidence(new EvidenceStore(_root), "fixed", retainRaw: false);
        var elapsed = new ComparisonCore.RunTiming(AgentElapsed: TimeSpan.FromSeconds(4));
        var result = new ComparisonCore.ExecutionResult(ComparisonCore.RunOutcome.Cancelled, Timing: elapsed);
        Assert.Equal(elapsed, usage.WithTelemetry(result).Timing);
        var call = CreateEvent("assistant.usage", """{"model":"fixed","duration":10.25,"timeToFirstTokenMs":0}""");
        usage.Record(call);
        usage.Record(call);
        Assert.Equal(new ComparisonCore.RunTiming(elapsed.AgentElapsed, TimeSpan.FromMilliseconds(10.25), TimeSpan.Zero),
            usage.WithTelemetry(result).Timing);

        usage.Record(CreateEvent("assistant.usage", """{"model":"fixed","duration":20,"timeToFirstTokenMs":5}"""));
        Assert.Equal(new ComparisonCore.RunTiming(elapsed.AgentElapsed, TimeSpan.FromMilliseconds(30.25)),
            usage.WithTelemetry(result).Timing);

        usage.Record(CreateEvent("assistant.usage", """{"model":"fixed","duration":-1,"timeToFirstTokenMs":-1}"""));
        Assert.Equal(elapsed, usage.WithTelemetry(result).Timing);
    }

    [Fact]
    public void ComparisonCallbackPersistsEphemeralEventsAndDoesNotReapplyReplayedCheckpoints()
    {
        var evidence = new EvidenceStore(_root);
        var usage = new SdkUsageEvidence(evidence, "fixed", retainRaw: false);
        var call = CreateEvent("assistant.usage",
            """{"model":"fixed","inputTokens":-1,"outputTokens":0,"reasoningTokens":2,"cost":99}""");
        var earlier = CreateEvent("session.usage_checkpoint", """{"totalNanoAiu":5}""", hasDelegate: false);
        var later = CreateEvent("session.usage_checkpoint", """{"totalNanoAiu":12}""", hasDelegate: false);
        var delegated = CreateEvent("session.usage_checkpoint", """{"totalNanoAiu":99}""");
        var auto = CreateEvent("session.auto_mode_resolved", """{"chosenModel":"different"}""");

        foreach (var item in new[] { call, earlier, later, earlier, delegated, auto, call })
        {
            usage.Record(item);
        }

        var units = Assert.IsType<ComparisonCore.ReportedRuntimeUsage>(usage.ReportedUnits());
        Assert.Equal(12m, units.Quantity);
        Assert.True(units.IsPartial);
        var counts = Assert.IsType<ComparisonCore.ReportedUsage>(usage.ReportedCounts());
        Assert.Null(counts.InputTokens);
        Assert.Equal(0L, counts.OutputTokens);
        Assert.Equal(2L, counts.ReasoningTokens);
        Assert.Equal((true, true), usage.ModelObservation());
        Assert.Equal(new[] { call, earlier, later, delegated, auto }.Select(item => item.ToJson()),
            File.ReadAllLines(Path.Combine(_root, SdkUsageEvidence.ComparisonJournal)));
    }

    [Fact]
    public void ComparisonCallbackRejectsRegisteredSecretsInStructuredEventValues()
    {
        const string registered = "synthetic recording \"label\"";
        var evidence = new EvidenceStore(_root);
        evidence.AddSecret(registered);
        var usage = new SdkUsageEvidence(evidence, "fixed", retainRaw: false);
        var rejected = CreateEvent("assistant.usage", JsonSerializer.Serialize(new { model = "fixed", apiCallId = registered, inputTokens = 7 }));

        usage.Record(rejected);

        Assert.Contains(nameof(SecretLeakException), Assert.Throws<InvalidOperationException>(usage.ThrowIfFailed).Message);
        Assert.Null(usage.ReportedCounts());
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RestartRecoversPartialUsageFromInterruptedExecutionWithoutDispatchingAgain(bool truncated, bool noMeasurements)
    {
        Guid comparisonId;
        var adapter = new ComparisonRunAdapter(new ComparisonPreflight());
        using (var workflow = new ComparisonCore.ComparisonWorkflow(_root, new InterruptedExecutor(request =>
        {
            _recoveryRoot = Path.Combine(RunPaths.RunsRoot, $"comparison-{request.RunId:N}");
            var evidence = new EvidenceStore(new RunPaths(_recoveryRoot).Evidence);
            var usage = new SdkUsageEvidence(evidence, retainRaw: false);
            if (!noMeasurements)
            {
                var call = CreateEvent("assistant.usage",
                    """{"model":"","inputTokens":3,"outputTokens":0,"duration":250,"copilotUsage":{"totalNanoAiu":7}}""");
                usage.Record(call);
                evidence.AppendLine(SdkUsageEvidence.ComparisonJournal, call.ToJson());
            }
            usage.Record(CreateEvent("assistant.turn_end", """{"turnId":"1","model":"observed"}"""));
            if (truncated)
            {
                File.AppendAllText(Path.Combine(evidence.Directory, SdkUsageEvidence.ComparisonJournal), "{\"type\":");
            }
            if (noMeasurements)
            {
                using var lockedEvents = File.Open(Path.Combine(_root, "artifacts", request.RunId.ToString("N"), "events.jsonl"),
                    FileMode.Open, FileAccess.Read, FileShare.None);
                request.Events!.Report(new(ComparisonCore.RunEventKind.Session, "assistant.usage"));
            }
        }), adapter))
        {
            var task = new ComparisonCore.TaskDefinition("task", "commit", "prompt", "fixture",
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), []);
            var configuration = ComparisonPreflight.Effective("config", new(ComparisonCore.ModelStrategyKind.Fixed, "fixed"));
            var comparison = workflow.CreateComparison([task], [configuration], repetitions: 1);
            comparisonId = comparison.Id;
            await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(comparisonId, 1));
            Assert.Null(Assert.Single(workflow.GetRuns(comparisonId)).Usage);
        }

        string? diagnostic;
        using (var restarted = new ComparisonCore.ComparisonWorkflow(_root, adapter, adapter))
        {
            var run = Assert.Single(restarted.GetRuns(comparisonId));
            Assert.Equal(ComparisonCore.RunOutcome.Interrupted, run.Outcome);
            Assert.Null(run.AgentOutcome);
            Assert.Null(run.Timing?.AgentElapsed);
            Assert.Equal("observed", Assert.Single(run.Models!.ModelIds));
            if (noMeasurements)
            {
                Assert.Null(run.Usage);
                Assert.Null(run.RuntimeUsage);
            }
            else
            {
                Assert.Equal(TimeSpan.FromMilliseconds(250), run.Timing?.ApiDuration);
                Assert.Equal(3L, run.Usage?.InputTokens);
                Assert.Equal(0L, run.Usage?.OutputTokens);
                Assert.Equal(ComparisonCore.UsageCompleteness.Partial, run.Usage?.Completeness);
                Assert.Equal(ComparisonCore.UsageCompleteness.Partial, run.Models.Completeness);
                Assert.Equal(7m, run.RuntimeUsage?.Quantity);
                Assert.True(run.RuntimeUsage?.IsPartial);
            }
            diagnostic = run.Diagnostic;
            if (truncated)
            {
                Assert.Contains("usage evidence could not be fully recovered", diagnostic);
                if (noMeasurements)
                {
                    Assert.Contains("Some execution events could not be saved.", diagnostic);
                }
            }
            else
            {
                Assert.Null(diagnostic);
            }
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ExecuteAsync(comparisonId, 1));
            Assert.Contains("already started", refusal.Message);
            Assert.Equal(run.Id, Assert.Single(restarted.GetRuns(comparisonId)).Id);
        }

        using var reopenedAgain = new ComparisonCore.ComparisonWorkflow(_root, adapter, adapter);
        Assert.Equal(diagnostic, Assert.Single(reopenedAgain.GetRuns(comparisonId)).Diagnostic);
    }

    private sealed class InterruptedExecutor(Action<ComparisonCore.ExecutionRequest> record) : ComparisonCore.IRunExecutor
    {
        public Task<ComparisonCore.ExecutionResult> ExecuteAsync(ComparisonCore.ExecutionRequest request, CancellationToken cancellationToken)
        {
            record(request);
            throw new IOException("Execution stopped before returning a result.");
        }
    }

    [Fact]
    public void LiveCallback_ReportsRejectedEvidenceEvenAfterAnotherWriteSucceeds()
    {
        const string rejectedValue = "synthetic-registered-secret";
        var evidence = new EvidenceStore(_root);
        evidence.AddSecret(rejectedValue);
        var usage = new SdkUsageEvidence(evidence);
        var onEvent = Assert.IsType<Action<SessionEvent>>(SdkRuntimeGate.CreateSessionOptions(evidence, usage, []).Events?.OnEvent);
        var retained = CreateEvent("assistant.usage", """{"model":"synthetic"}""");

        onEvent(CreateEvent("assistant.usage", $$"""{"model":"{{rejectedValue}}"}"""));
        onEvent(retained);

        var failure = Assert.Throws<InvalidOperationException>(usage.ThrowIfFailed);
        Assert.Contains(nameof(SecretLeakException), failure.Message);
        Assert.DoesNotContain(rejectedValue, failure.ToString());
        Assert.Equal(retained.ToJson(), Assert.Single(File.ReadAllLines(Path.Combine(_root, "usage.jsonl"))));
    }

    [Fact]
    public void LiveCallback_CollectsTurnEndModelsAndRejectsSecretBearingOnes()
    {
        const string rejectedValue = "synthetic-registered-secret";
        var evidence = new EvidenceStore(_root);
        evidence.AddSecret(rejectedValue);
        var usage = new SdkUsageEvidence(evidence, "fixed", retainRaw: false);
        var onEvent = Assert.IsType<Action<SessionEvent>>(SdkRuntimeGate.CreateSessionOptions(evidence, usage, []).Events?.OnEvent);

        onEvent(CreateEvent("assistant.turn_end", """{"turnId":"1","model":"fixed"}"""));
        onEvent(CreateEvent("assistant.turn_end", """{"turnId":"2","model":"fixed"}"""));
        onEvent(CreateEvent("assistant.turn_end", $$"""{"turnId":"3","model":"{{rejectedValue}}"}"""));
        onEvent(CreateEvent("assistant.turn_end", """{"turnId":"4","model":"router"}"""));
        onEvent(CreateEvent("assistant.turn_end", """{"turnId":"5"}"""));

        Assert.Equal(new[] { "fixed", "router" }, usage.ReportedModels().ToArray());
        Assert.Null(usage.ReportedCounts());
        Assert.Equal(0, usage.ModelCalls);
        Assert.Contains(nameof(SecretLeakException), Assert.Throws<InvalidOperationException>(usage.ThrowIfFailed).Message);
        Assert.False(Directory.Exists(_root) && Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Any(file => File.ReadAllText(file).Contains(rejectedValue, StringComparison.Ordinal)));
    }

    private static SessionEvent CreateEvent(string type, string data, bool hasDelegate = true) => SessionEvent.FromJson($$"""
        {"type":"{{type}}","id":"{{Guid.NewGuid()}}","timestamp":"2026-01-01T00:00:00Z","parentId":null,
         "agentId":{{(hasDelegate ? "\"delegate-1\"" : "null")}},"ephemeral":{{(type == "assistant.usage" ? "true" : "false")}},"data":{{data}}}
        """);

    public void Dispose()
    {
        if (_recoveryRoot is not null && Directory.Exists(_recoveryRoot))
        {
            Directory.Delete(_recoveryRoot, recursive: true);
        }
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
