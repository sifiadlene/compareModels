using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

internal sealed class SdkSlugifyRun(
    TaskDefinition task, RunPaths paths, EvidenceStore evidence, JsonObject report, CancellationToken cancellationToken)
{
    public string Packages => task.Packages;

    public int RunTimeoutMinutes => task.RunTimeoutMinutes;

    public async Task ExecuteAsync(CopilotSession session, string model, ICollection<string> hostTools)
    {
        string prompt = task.Prompt.Replace("`run_command`", "`bash`", StringComparison.Ordinal);
        string approval = $"RUN {Path.GetFileName(paths.Root)}";
        string multiplier = report["modelMultiplier"]?.ToJsonString() ?? "unknown";
        if (evidence.ContainsSecret(model))
        {
            throw new InvalidOperationException("The model ID contains a registered secret.");
        }
        report["stage"] = "Approval";
        Console.WriteLine($"Ready: Task '{task.Id}', model '{model}' (multiplier {multiplier}), timeout {task.RunTimeoutMinutes} min.");
        Console.WriteLine("This is one billable Run, not one model call or a spending cap.");
        Console.Write($"Type {approval} to start: ");
        var terminal = await SubmitAsync(approval, _ => Task.Run(Console.ReadLine),
            token =>
            {
                evidence.WriteJson("sdk-run.json", report);
                return session.SendAndWaitAsync(prompt, TimeSpan.FromMinutes(task.RunTimeoutMinutes), token);
            },
#pragma warning disable MCPSDK001 // The pinned SDK's typed abort acknowledgement is evaluation-only.
            async token => (await session.Rpc.AbortAsync(cancellationToken: token)).Success,
#pragma warning restore MCPSDK001
            report, TimeSpan.FromMinutes(task.RunTimeoutMinutes), cancellationToken);
        if (terminal is null)
        {
            return;
        }

        report["stage"] = "RunEvidence";
        using var historyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        historyDeadline.CancelAfter(TimeSpan.FromSeconds(20));
        var events = await session.GetEventsAsync(historyDeadline.Token);
        var observed = ObserveTurn(events, terminal, prompt, model, hostTools, CompletedHandlerTools());
        report["agent"] = observed.Terminal ? "Finished" : "Unverified";
        report["runtimeExecutorDispatch"] = observed.ExecutorTool ? "Observed" : "Unverified";
        report["turnModelMismatch"] = observed.ModelMismatch;
        report["providerHostedToolEvents"] = CountProviderHostedTools(events);
        report["nonHostToolRequests"] = CountNonHostToolRequests(events, hostTools);
    }

    /// <summary>Provider-hosted server tools (such as hosted web search) leave progress events or serverTools payloads.</summary>
    internal static int CountProviderHostedTools(IEnumerable<SessionEvent> events) =>
#pragma warning disable MCPSDK001 // The pinned SDK's serverTools payload is evaluation-only.
        events.Count(item => item is AssistantServerToolProgressEvent
            || item is AssistantMessageEvent { Data.ServerTools.Items.Length: > 0 });
#pragma warning restore MCPSDK001

    internal static int CountNonHostToolRequests(IEnumerable<SessionEvent> events, ICollection<string> hostTools) =>
        events.OfType<AssistantMessageEvent>().SelectMany(message => message.Data.ToolRequests ?? [])
            .Count(request => !hostTools.Contains(request.Name));

    internal static async Task<AssistantMessageEvent?> SubmitAsync(
        string approval, Func<CancellationToken, Task<string?>> confirm,
        Func<CancellationToken, Task<AssistantMessageEvent?>> send, Func<CancellationToken, Task<bool>> abort,
        JsonObject report, TimeSpan runTimeout, CancellationToken cancellationToken)
    {
        using var consent = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        consent.CancelAfter(TimeSpan.FromMinutes(2));
        var response = await confirm(consent.Token).WaitAsync(consent.Token);
        consent.Token.ThrowIfCancellationRequested();
        if (response != approval)
        {
            report["reason"] = "The named Run was not confirmed.";
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(runTimeout);
        deadline.Token.ThrowIfCancellationRequested();
        report["inference"] = "Attempted";
        report["stage"] = "Send";
        report["agent"] = "Unverified";
        try
        {
            return await send(deadline.Token).WaitAsync(deadline.Token);
        }
        catch
        {
            // Loss of the reply does not establish that the runtime stopped processing the request.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                report["abort"] = await abort(cleanup.Token).WaitAsync(cleanup.Token) ? "Acknowledged" : "Rejected";
            }
            catch (Exception exception)
            {
                report["abort"] = $"Unverified ({exception.GetType().Name})";
            }
            throw;
        }
    }

    internal static (bool Terminal, bool ExecutorTool, bool ModelMismatch) ObserveTurn(
        IEnumerable<SessionEvent> events, AssistantMessageEvent terminal, string prompt, string model,
        ICollection<string> hostTools, IEnumerable<string> completedHandlerTools)
    {
        var root = events.Where(item => item.AgentId is null).ToArray();
        var messages = root.OfType<UserMessageEvent>().ToArray();
        if (messages is not [var submitted] || submitted.Data.Content != prompt
            || string.IsNullOrEmpty(submitted.Data.MessageId) || terminal.AgentId is not null
            || string.IsNullOrWhiteSpace(terminal.Data.Content)
            || terminal.Data.OriginatingMessageId != submitted.Data.MessageId)
        {
            return default;
        }

        var turn = root.SkipWhile(item => item.Id != submitted.Id).Skip(1).ToArray();
        var replies = turn.OfType<AssistantMessageEvent>()
            .Where(message => message.Data.OriginatingMessageId == submitted.Data.MessageId).ToArray();
        if (replies.LastOrDefault()?.Id != terminal.Id || turn.OfType<SessionErrorEvent>().Any()
            || terminal.Data.ToolRequests is { Length: > 0 })
        {
            return default;
        }

        var handlerNames = completedHandlerTools.ToHashSet(StringComparer.Ordinal);
        var successfulCalls = turn.OfType<ToolExecutionCompleteEvent>().Where(item => item.Data.Success)
            .Select(item => item.Data.ToolCallId).ToHashSet(StringComparer.Ordinal);
        bool tool = replies.SelectMany(message => message.Data.ToolRequests ?? [])
            .Any(request => !string.IsNullOrEmpty(request.ToolCallId) && hostTools.Contains(request.Name)
                && handlerNames.Contains(request.Name) && successfulCalls.Contains(request.ToolCallId));
        bool differentModel = turn.OfType<AssistantTurnEndEvent>()
            .Any(item => item.Data.Model is { Length: > 0 } actual && actual != model);
        return (true, tool, differentModel);
    }

    private IEnumerable<string> CompletedHandlerTools()
    {
        string ledger = Path.Combine(evidence.Directory, "tools.jsonl");
        if (!File.Exists(ledger))
        {
            yield break;
        }

        foreach (string entry in File.ReadLines(ledger))
        {
            using var record = JsonDocument.Parse(entry);
            if (record.RootElement.GetProperty("status").GetString() == "completed"
                && record.RootElement.GetProperty("tool").GetString() is { } name)
            {
                yield return name;
            }
        }
    }

    public void RecordUsage(SdkUsageEvidence usage)
    {
        var (matched, contradicted) = usage.ModelObservation();
        report["usage"] = contradicted || report["turnModelMismatch"]?.GetValue<bool>() == true
            ? "ModelMismatch" : matched ? "MatchingModelObserved" : "Incomplete";
        report["usageTotals"] = "Unknown";
    }

    public async Task EvaluateAsync(PreparedImage image, RunLedger ledger)
    {
        if (report["agent"]?.GetValue<string>() != "Finished"
            || report["runtimeExecutorDispatch"]?.GetValue<string>() != "Observed")
        {
            if (report["inference"]?.GetValue<string>() == "Attempted")
            {
                report["reason"] = "A terminal response and corroborated executor dispatch are required.";
            }
            return;
        }
        if (!RolesReleased(report))
        {
            throw new InvalidOperationException("Refusing Evaluation before both Run roles are released.");
        }

        report["stage"] = "Evaluation";
        report["evaluation"] = "Error";
        var checks = await ProtectedSlugifyEvaluation.EvaluateAsync(paths, image, cancellationToken,
            () => report["evaluationCleanupVerified"] = true, ledger);
        report["checks"] = JsonSerializer.SerializeToNode(checks, new JsonSerializerOptions(JsonSerializerOptions.Web)
        {
            Converters = { new JsonStringEnumConverter<EvaluationOutcome>() }
        });
        report["evaluation"] = checks.All(check => check.Outcome == EvaluationOutcome.Passed) ? "Passed" : "Failed";
        if (report["evaluation"]?.GetValue<string>() == "Failed")
        {
            report["reason"] = "Protected checks did not all pass.";
        }
        else if (report["usage"]?.GetValue<string>() != "MatchingModelObserved")
        {
            report["reason"] = "The reported model evidence was missing or contradictory.";
        }
        else if (!OnlyHostTools(report))
        {
            report["reason"] = "The Run used a provider-hosted or non-host-owned tool.";
        }
    }

    private static bool OnlyHostTools(JsonObject report) => report["providerHostedToolEvents"]?.GetValue<int>() == 0
        && report["nonHostToolRequests"]?.GetValue<int>() == 0;

    internal static bool RolesReleased(JsonObject report) => report["executorContainerDeleted"]?.GetValue<bool>() == true
        && report["executorSessionReleased"]?.GetValue<bool>() == true && report["agentCleanup"] is not null;

    internal static string Outcome(JsonObject report) => report["cleanup"]?.GetValue<string>() != "Complete" ? "Failed"
        : report["inference"]?.GetValue<string>() == "NotSent" ? "Blocked"
        : report["evaluation"]?.GetValue<string>() == "Passed"
            && report["usage"]?.GetValue<string>() == "MatchingModelObserved" && OnlyHostTools(report) ? "Passed" : "Failed";
}
