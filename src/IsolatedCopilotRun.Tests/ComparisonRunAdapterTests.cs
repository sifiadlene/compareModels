using ComparisonCore;
using Microsoft.Copilot;
using Xunit;

namespace IsolatedCopilotRun.Tests;

public sealed class ComparisonRunAdapterTests
{
    private const string Prompt = "Explain sample.py";
    private const string Model = "test-model";

    [Fact]
    public void DeletingRetainedEvidenceReportsAnInvalidRunDirectory()
    {
        string root = Directory.CreateTempSubdirectory("comparison-runtime-evidence-").FullName;
        try
        {
            Guid runId = Guid.NewGuid();
            string runDirectory = Path.Combine(root, $"comparison-{runId:N}");
            File.WriteAllText(runDirectory, "unrelated");

            Assert.Throws<IOException>(() => ComparisonRunAdapter.DeleteRetainedEvidence(root, runId));
            Assert.Equal("unrelated", File.ReadAllText(runDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DeletingRetainedEvidenceLeavesWorkAndOtherRunsUntouched()
    {
        string root = Directory.CreateTempSubdirectory("comparison-runtime-evidence-").FullName;
        try
        {
            Guid selected = Guid.NewGuid();
            var paths = new RunPaths(Path.Combine(root, $"comparison-{selected:N}"));
            var other = new RunPaths(Path.Combine(root, $"comparison-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(paths.Evidence);
            Directory.CreateDirectory(paths.Work);
            Directory.CreateDirectory(other.Evidence);
            File.WriteAllText(Path.Combine(paths.Evidence, "usage.jsonl"), "retained");
            File.WriteAllText(Path.Combine(paths.Work, "sentinel"), "unrelated");

            ComparisonRunAdapter.DeleteRetainedEvidence(root, selected);
            ComparisonRunAdapter.DeleteRetainedEvidence(root, selected);

            Assert.False(Directory.Exists(paths.Evidence));
            Assert.True(File.Exists(Path.Combine(paths.Work, "sentinel")));
            Assert.True(Directory.Exists(other.Evidence));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VerifiedTurn_FinishesAndReturnsTheResponseAsEvidence()
    {
        var reply = Reply("It prints old.");
        var turn = new FakeTurn { Reply = reply, Events = Turn(reply) };
        var (result, response, toolStop) = await SubmitAsync(turn, Admitted());

        Assert.Equal(RunOutcome.Finished, result.Outcome);
        Assert.Null(result.Diagnostic);
        Assert.NotNull(result.Timing);
        Assert.Equal("It prints old.", response);
        Assert.Equal(0, turn.Aborts);
        // The turn is over, so a late tool call cannot reach the executor before capture.
        Assert.True(toolStop.IsCancellationRequested);
    }

    [Theory]
    [InlineData("no-inference")]
    [InlineData("no-reply")]
    [InlineData("provider-hosted")]
    [InlineData("non-host-tool")]
    [InlineData("wrong-model")]
    public async Task UnverifiedTurn_IsAnErrorWithoutRetainingItsResponse(string scenario)
    {
        var reply = Reply("Done");
        var events = scenario switch
        {
            "provider-hosted" => [.. Turn(reply), Event("assistant.server_tool_progress",
                """{"kind":"web_search","status":"searching","outputIndex":0}""")],
            "non-host-tool" => [.. Turn(reply), Event("assistant.message",
                """{"messageId":"m9","content":"","toolRequests":[{"toolCallId":"c9","name":"web_fetch","arguments":{}}]}""")],
            "wrong-model" => Turn(reply, model: "other-model"),
            _ => Turn(reply)
        };
        var turn = new FakeTurn { Reply = scenario == "no-reply" ? null : reply, Events = events };

        var (result, response, _) = await SubmitAsync(turn, scenario == "no-inference" ? Guard() : Admitted());

        Assert.Equal(RunOutcome.Error, result.Outcome);
        Assert.Contains("were not verified", result.Diagnostic);
        Assert.Null(response);
    }

    [Theory]
    [InlineData("timeout", true, RunOutcome.TimedOut, "TimeoutException", "acknowledged")]
    [InlineData("deadline", true, RunOutcome.TimedOut, "TaskCanceledException", "acknowledged")]
    [InlineData("infrastructure", false, RunOutcome.Error, "IOException", "rejected")]
    [InlineData("abort-fails", null, RunOutcome.Error, "IOException", "unverified")]
    public async Task FailedAttempt_StopsToolsAbortsAndMapsTheOutcome(string scenario, bool? aborted, RunOutcome outcome,
        string exception, string abort)
    {
        var turn = new FakeTurn
        {
            Send = token => scenario switch
            {
                "timeout" => throw new TimeoutException(),
                "deadline" => Task.Delay(Timeout.Infinite, token).ContinueWith<AssistantMessageEvent?>(_ => null, token),
                _ => throw new IOException()
            },
            Abort = aborted
        };

        var (result, response, toolStop) = await SubmitAsync(turn, Admitted(),
            scenario == "deadline" ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(30));

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal($"Agent attempt ended ({exception}); abort {abort}.", result.Diagnostic);
        Assert.Null(response);
        Assert.True(toolStop.IsCancellationRequested);
        Assert.Equal(1, turn.Aborts);
    }

    [Fact]
    public async Task CancelledRun_IsCancelledNotTimedOut()
    {
        using var cancel = new CancellationTokenSource();
        var turn = new FakeTurn
        {
            Send = async token =>
            {
                await cancel.CancelAsync();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            }
        };

        var (result, _, toolStop) = await SubmitAsync(turn, Admitted(), cancellationToken: cancel.Token);

        Assert.Equal(RunOutcome.Cancelled, result.Outcome);
        Assert.True(toolStop.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false, RunOutcome.Error)]
    [InlineData(true, RunOutcome.Cancelled)]
    public async Task UnauditableTurn_IsNotFinished(bool cancelled, RunOutcome outcome)
    {
        using var cancel = new CancellationTokenSource();
        var turn = new FakeTurn
        {
            Reply = Reply("Done"),
            ReadEvents = async () =>
            {
                if (cancelled)
                {
                    await cancel.CancelAsync();
                    throw new OperationCanceledException(cancel.Token);
                }
                throw new IOException();
            }
        };

        var (result, response, _) = await SubmitAsync(turn, Admitted(), cancellationToken: cancel.Token);

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal("The agent turn could not be audited.", result.Diagnostic);
        Assert.Null(response);
    }

    [Theory]
    [InlineData("mcp_notes_read_note", RunOutcome.Finished)]
    [InlineData("mcp_notes_write_note", RunOutcome.Error)]
    [InlineData("mcp_other_read_note", RunOutcome.Error)]
    public async Task McpToolRequests_CountAsSessionToolsOnlyWhenConfigured(string tool, RunOutcome outcome)
    {
        var reply = Reply("Done");
        var turn = new FakeTurn
        {
            Reply = reply,
            Events = [.. Turn(reply), Event("assistant.message",
                $$$"""{"messageId":"m9","content":"","toolRequests":[{"toolCallId":"c9","name":"{{{tool}}}","arguments":{}}]}""")]
        };
        var configuration = ComparisonPreflight.Effective(new ConfigurationDraft("mcp", new(ModelStrategyKind.Fixed, Model), ["view"],
            McpServers: [new("notes", ["python3", "notes.py"], ["read_note"])]));

        var (result, _, _) = await SubmitAsync(turn, Admitted(), configuration: configuration);

        Assert.Equal(outcome, result.Outcome);
    }

    private static async Task<(ExecutionResult Result, string? Response, CancellationTokenSource ToolStop)> SubmitAsync(
        FakeTurn turn, InferenceGuard guard, TimeSpan? timeout = null, CancellationToken cancellationToken = default,
        Configuration? configuration = null)
    {
        configuration ??= ComparisonPreflight.Effective(new ConfigurationDraft("read-only",
            new(ModelStrategyKind.Fixed, Model), ["view"]));
        var request = new ExecutionRequest(Guid.NewGuid(), "commit", Prompt, "environment",
            timeout ?? TimeSpan.FromSeconds(30), configuration);
        var toolStop = new CancellationTokenSource();
        turn.Guard = guard;
        var (result, response) = await ComparisonRunAdapter.SubmitAsync(turn, guard, request, toolStop, cancellationToken);
        return (result, response, toolStop);
    }

    private static InferenceGuard Guard() => new("api.example.test", ["view"], comparison: true, model: Model);

    private static InferenceGuard Admitted()
    {
        var guard = Guard();
        guard.Decisions.Enqueue(new("POST", "api.example.test", "/responses", null, "view", true, "allowed"));
        return guard;
    }

    private static AssistantMessageEvent Reply(string content) => Assert.IsType<AssistantMessageEvent>(Event("assistant.message",
        $$"""{"messageId":"assistant-1","content":"{{content}}","originatingMessageId":"user-1"}"""));

    private static SessionEvent[] Turn(AssistantMessageEvent reply, string model = Model) =>
    [
        Event("user.message", $$"""{"content":"{{Prompt}}","messageId":"user-1"}"""),
        reply,
        Event("assistant.turn_end", $$"""{"turnId":"turn-1","model":"{{model}}"}""")
    ];

    private static SessionEvent Event(string type, string data) => SessionEvent.FromJson($$"""
        {"type":"{{type}}","id":"{{Guid.NewGuid()}}","timestamp":"2026-01-01T00:00:00Z","parentId":null,"data":{{data}}}
        """);

    private sealed class FakeTurn : IAgentTurn
    {
        public InferenceGuard? Guard { get; set; }
        public AssistantMessageEvent? Reply { get; init; }
        public IReadOnlyList<SessionEvent> Events { get; init; } = [];
        public Func<CancellationToken, Task<AssistantMessageEvent?>>? Send { get; init; }
        public Func<Task<IReadOnlyList<SessionEvent>>>? ReadEvents { get; init; }
        public bool? Abort { get; init; } = true;
        public int Aborts { get; private set; }

        public Task<AssistantMessageEvent?> SendAndWaitAsync(string prompt, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Assert.Equal(Prompt, prompt);
            return Send?.Invoke(cancellationToken) ?? Task.FromResult(Reply);
        }

        public Task<IReadOnlyList<SessionEvent>> GetEventsAsync(CancellationToken cancellationToken) =>
            ReadEvents?.Invoke() ?? Task.FromResult(Events);

        public Task<bool> AbortAsync(CancellationToken cancellationToken)
        {
            Aborts++;
            return Abort is { } acknowledged ? Task.FromResult(acknowledged) : throw new IOException();
        }
    }
}
