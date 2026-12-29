using System.Text.Json.Nodes;
using Microsoft.Copilot;
using Xunit;

namespace IsolatedCopilotRun.Tests;

public sealed class SdkSlugifyRunTests
{
    private const string Approval = "RUN sdk-run-example";
    private const string Prompt = "Implement slugify";
    private const string Model = "fixed-model";

    [Theory]
    [InlineData(null)]
    [InlineData("RUN")]
    [InlineData("RUN sdk-run-other")]
    public async Task UnconfirmedAttemptDoesNotSend(string? response)
    {
        var report = new JsonObject { ["inference"] = "NotSent" };
        var result = await SdkSlugifyRun.SubmitAsync(Approval, _ => Task.FromResult(response),
            _ => throw new InvalidOperationException("Unexpected send"), _ => throw new InvalidOperationException("Unexpected abort"),
            report, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(result);
        Assert.Equal("NotSent", report["inference"]!.GetValue<string>());
    }

    [Fact]
    public async Task AConfirmedAttemptSendsOnlyOnce()
    {
        int sends = 0;
        var report = new JsonObject();
        var terminal = Assert.IsType<AssistantMessageEvent>(Event("assistant.message", """{"messageId":"assistant-1","content":"Completed"}"""));
        var result = await SdkSlugifyRun.SubmitAsync(Approval, _ => Task.FromResult<string?>(Approval),
            _ => { sends++; return Task.FromResult<AssistantMessageEvent?>(terminal); },
            _ => throw new InvalidOperationException("Unexpected abort"),
            report, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Same(terminal, result);
        Assert.Equal(1, sends);
        Assert.Equal("Attempted", report["inference"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("approval")]
    [InlineData("send")]
    [InlineData("runtime-timeout")]
    public async Task InterruptedAttemptAbortsOnlyAfterSendWithAFreshToken(string interrupt)
    {
        using var cancellation = new CancellationTokenSource();
        var report = new JsonObject { ["inference"] = "NotSent" };
        var pending = new TaskCompletionSource<AssistantMessageEvent?>();
        int sends = 0;
        int aborts = 0;
        var result = SdkSlugifyRun.SubmitAsync(Approval,
            _ =>
            {
                if (interrupt == "approval")
                {
                    cancellation.Cancel();
                }
                return Task.FromResult<string?>(Approval);
            },
            _ =>
            {
                sends++;
                if (interrupt == "runtime-timeout")
                {
                    throw new TimeoutException();
                }
                cancellation.Cancel();
                return pending.Task;
            },
            token => { Assert.False(token.IsCancellationRequested); aborts++; return Task.FromResult(true); },
            report, TimeSpan.FromSeconds(5), cancellation.Token);

        if (interrupt == "runtime-timeout")
        {
            await Assert.ThrowsAsync<TimeoutException>(() => result);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        }
        Assert.Equal(interrupt == "approval" ? 0 : 1, sends);
        Assert.Equal(sends, aborts);
        Assert.Equal(sends == 0 ? "NotSent" : "Attempted", report["inference"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("matching", true, true, false)]
    [InlineData("wrong-response", false, false, false)]
    [InlineData("wrong-call", true, false, false)]
    [InlineData("missing-executor", true, false, false)]
    [InlineData("wrong-model", true, true, true)]
    public void TurnRequiresCorrelatedRuntimeAndHandlerEvidence(string scenario, bool terminal, bool tools, bool mismatch)
    {
        var user = Event("user.message", """{"content":"Implement slugify","messageId":"user-1"}""");
        var request = Event("assistant.message",
            """{"messageId":"assistant-1","content":"","originatingMessageId":"user-1","toolRequests":[{"name":"edit","toolCallId":"call-1","arguments":{}}]}""");
        var completion = Event("tool.execution_complete", scenario == "wrong-call"
            ? """{"toolCallId":"other-call","success":true}""" : """{"toolCallId":"call-1","success":true}""");
        var reply = Assert.IsType<AssistantMessageEvent>(Event("assistant.message", scenario == "wrong-response"
            ? """{"messageId":"assistant-2","content":"Done","originatingMessageId":"other-user"}"""
            : """{"messageId":"assistant-2","content":"Done","originatingMessageId":"user-1"}"""));
        var turnEnd = Event("assistant.turn_end", $$"""
            {"turnId":"turn-1","model":"{{(scenario == "wrong-model" ? "other-model" : Model)}}"}
            """);

        Assert.Equal((terminal, tools, mismatch), SdkSlugifyRun.ObserveTurn([user, request, completion, reply, turnEnd],
            reply, Prompt, Model, ["edit"], scenario == "missing-executor" ? [] : ["edit"]));
    }

    [Fact]
    public async Task ProtectedEvaluationCannotStartWhileExecutorSessionIsUnverified()
    {
        var report = new JsonObject
        {
            ["agent"] = "Finished", ["runtimeExecutorDispatch"] = "Observed",
            ["executorContainerDeleted"] = true, ["agentCleanup"] = "Complete", ["evaluation"] = "NotRun"
        };
        var run = new SdkSlugifyRun(new("slugify", "", Prompt, "python3", "blocked", "", 1),
            new("not-used"), null!, report, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.EvaluateAsync(new("", "", "", ""), new RunLedger("cm5-test", "")));
        Assert.Equal("NotRun", report["evaluation"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Passed", "MatchingModelObserved", "Complete", 0, 0, "Passed")]
    [InlineData("Failed", "MatchingModelObserved", "Complete", 0, 0, "Failed")]
    [InlineData("Passed", "Incomplete", "Complete", 0, 0, "Failed")]
    [InlineData("Passed", "ModelMismatch", "Complete", 0, 0, "Failed")]
    [InlineData("Passed", "MatchingModelObserved", "RunRolesReleased", 0, 0, "Failed")]
    [InlineData("Passed", "MatchingModelObserved", "Complete", 1, 0, "Failed")]
    [InlineData("Passed", "MatchingModelObserved", "Complete", 0, 1, "Failed")]
    public void ACompletedAgentAloneCannotMakeTheRunPass(
        string evaluation, string usage, string cleanup, int hostedTools, int nonHostTools, string outcome)
    {
        Assert.Equal(outcome, SdkSlugifyRun.Outcome(new()
        {
            ["agent"] = "Finished", ["inference"] = "Attempted", ["evaluation"] = evaluation,
            ["usage"] = usage, ["cleanup"] = cleanup,
            ["providerHostedToolEvents"] = hostedTools, ["nonHostToolRequests"] = nonHostTools
        }));
    }

    [Fact]
    public void RunAudit_CountsProviderHostedAndNonHostToolUse()
    {
        SessionEvent[] events =
        [
            Event("assistant.message", """{"messageId":"m1","content":"","toolRequests":[{"toolCallId":"c1","name":"bash","arguments":{}}]}"""),
            Event("assistant.server_tool_progress", """{"kind":"web_search","status":"searching","outputIndex":0}"""),
            Event("assistant.message", """{"messageId":"m2","content":"","serverTools":{"provider":"openai-responses","items":[{}]},"toolRequests":[{"toolCallId":"c2","name":"web_fetch","arguments":{}}]}"""),
        ];

        Assert.Equal(2, SdkSlugifyRun.CountProviderHostedTools(events));
        Assert.Equal(1, SdkSlugifyRun.CountNonHostToolRequests(events, ["bash", "view"]));
        Assert.Equal(0, SdkSlugifyRun.CountProviderHostedTools(events[..1]));
    }

    private static SessionEvent Event(string type, string data) => SessionEvent.FromJson($$"""
        {"type":"{{type}}","id":"{{Guid.NewGuid()}}","timestamp":"2026-01-01T00:00:00Z","parentId":null,"data":{{data}}}
        """);
}
