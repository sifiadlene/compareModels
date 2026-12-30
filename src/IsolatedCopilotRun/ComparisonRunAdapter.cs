using System.Diagnostics;
using System.Text;
using ComparisonCore;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

public sealed class ComparisonRunAdapter(ComparisonPreflight preflight) : IRunExecutor, IRunEvaluator
{
    public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
    {
        ExecutionResult? agent = null;
        SdkUsageEvidence? usage = null;
        RunArtifacts? artifacts = null;
        byte[]? archive = null;
        string? candidateIdentity = null;
        string? captureFailure = null;
        bool executorLost = false;
        // Cancelled with the Run or at its deadline, so no further host tool call reaches the executor.
        using var toolStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (!TaskLimits.IsSupportedRunTimeout(request.Timeout))
            {
                throw new ComparisonBlockedException("The Run's execution limit is outside the supported range.");
            }
            var inputs = await preflight.RecheckAsync(request.RepositoryPath, request.StartingCommit, request.BaselineIdentity,
                request.PreparedEnvironment, request.AgentEnvironment, request.PreparedState, request.Configuration, cancellationToken);
            await preflight.WithVerifiedSessionAsync(request.RunId, request.Configuration.Strategy.ModelId!, inputs.TaskImage, inputs.AgentImage, inputs.WslVersion, inputs.Snapshot,
                async (session, collected, guard) =>
                {
                    usage = collected;
                    collected.Events = request.Events;
                    agent = await SubmitAsync(session, guard, request, toolStop, cancellationToken);
                },
                cancellationToken, async (executor, evidence, token) =>
                {
                    if (token.IsCancellationRequested || agent is null or { Outcome: RunOutcome.Cancelled })
                    {
                        return;
                    }
                    request.Events?.Report(new(RunEventKind.Stage, "Capture"));
                    executorLost = executor.IsLost;
                    try
                    {
                        await executor.KillWorkloadAsync();
                        var candidate = await ComparisonSnapshot.FromArchiveAsync(
                            await executor.CaptureAsync(token, ComparisonSnapshot.MaxTarSize), token, inputs.Snapshot);
                        if (candidate.Files.Values.Any(
                            file => evidence.ContainsSecret(Encoding.UTF8.GetString(file.Content))))
                        {
                            throw new SecretLeakException("candidate");
                        }
                        string patch = await ComparisonPatch.CreateAsync(inputs.Snapshot, candidate, token);
                        if (evidence.ContainsSecret(patch))
                        {
                            throw new SecretLeakException("candidate");
                        }
                        archive = candidate.ToArchive();
                        candidateIdentity = candidate.GetIdentity();
                        artifacts = new(patch);
                    }
                    catch (Exception exception) when (ComparisonPreflight.IsInfrastructure(exception)
                        || exception is InvalidDataException or DecoderFallbackException)
                    {
                        captureFailure = $"Candidate capture or diff is unavailable ({exception.GetType().Name}).";
                    }
                }, runTimeout: request.Timeout, events: request.Events, toolStop: toolStop.Token);
            if (agent is null)
            {
                throw new RunInfrastructureException("The approved Run did not reach submission.", CleanupStatus.Verified);
            }
            return agent with
            {
                Usage = usage?.ReportedCounts(),
                RuntimeUsage = usage?.ReportedUnits(),
                ReportedModels = usage?.ReportedModels() ?? default,
                Cleanup = CleanupStatus.Verified,
                Artifacts = artifacts,
                CandidateIdentity = candidateIdentity,
                CandidateArchive = archive,
                Diagnostic = Join(agent.Diagnostic, captureFailure is not null && agent.Outcome == RunOutcome.TimedOut && executorLost
                    ? captureFailure + " A tool call stopped at the execution limit ends its executor, so no candidate remains."
                    : captureFailure)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(RunOutcome.Cancelled, Usage: usage?.ReportedCounts(), Timing: agent?.Timing,
                RuntimeUsage: usage?.ReportedUnits(), Cleanup: CleanupStatus.Verified, ReportedModels: usage?.ReportedModels() ?? default);
        }
        catch (RunInfrastructureException exception)
        {
            return new(agent?.Outcome ?? (cancellationToken.IsCancellationRequested ? RunOutcome.Cancelled : RunOutcome.Error),
                Usage: usage?.ReportedCounts(), Timing: agent?.Timing, RuntimeUsage: usage?.ReportedUnits(),
                Cleanup: exception.Cleanup, Diagnostic: Join(agent?.Diagnostic, exception.Message),
                ReportedModels: usage?.ReportedModels() ?? default);
        }
        catch (Exception exception) when (exception is ComparisonBlockedException || ComparisonPreflight.IsInfrastructure(exception))
        {
            return new(RunOutcome.Error, Timing: agent?.Timing, Cleanup: CleanupStatus.Verified,
                Diagnostic: $"The approved Run could not start ({exception.GetType().Name}).",
                ReportedModels: usage?.ReportedModels() ?? default);
        }
    }

    public async Task<IReadOnlyList<CommandReport>> EvaluateAsync(EvaluationRequest request, CancellationToken cancellationToken)
    {
        if (request.CandidateIdentity is not { } identity || request.CandidateArchive is not { } archive)
        {
            throw new RunInfrastructureException("The protected Evaluation has no verified candidate snapshot.");
        }
        try
        {
            var candidate = await ComparisonSnapshot.FromArchiveAsync(archive.ToArray(), cancellationToken);
            var image = await ComparisonPreflight.LoadTaskImageAsync(request.Task.PreparedEnvironment, cancellationToken);
            return [await ProtectedLineEvaluation.EvaluateAsync(image, candidate, identity, request.Task.Checks.Single(), cancellationToken)];
        }
        catch (RunInfrastructureException)
        {
            throw;
        }
        catch (Exception exception) when (ComparisonPreflight.IsInfrastructure(exception) || exception is ComparisonBlockedException
            or InvalidDataException)
        {
            throw new RunInfrastructureException($"The protected Evaluation could not run ({exception.GetType().Name}).");
        }
    }

    private static async Task<ExecutionResult> SubmitAsync(CopilotSession session, InferenceGuard guard,
        ExecutionRequest request, CancellationTokenSource toolStop, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Timeout);
        using var stopTools = deadline.Token.Register(toolStop.Cancel);
        deadline.Token.ThrowIfCancellationRequested();
        request.Events?.Report(new(RunEventKind.Stage, "Agent"));
        long started = Stopwatch.GetTimestamp();
        AssistantMessageEvent? reply;
        try
        {
            guard.AllowInference(true);
            reply = await session.SendAndWaitAsync(request.Prompt, request.Timeout, deadline.Token).WaitAsync(deadline.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException || ComparisonPreflight.IsInfrastructure(exception))
        {
            var timing = new RunTiming(AgentElapsed: Stopwatch.GetElapsedTime(started));
            // Host tools stop first so an infrastructure failure cannot leave a tool running during the abort.
            toolStop.Cancel();
            guard.AllowInference(false);
            string abort = await AbortAsync(session);
            var outcome = cancellationToken.IsCancellationRequested ? RunOutcome.Cancelled
                : deadline.IsCancellationRequested || exception is TimeoutException ? RunOutcome.TimedOut : RunOutcome.Error;
            return new(outcome, Timing: timing, Diagnostic: $"Agent attempt ended ({exception.GetType().Name}); abort {abort}.");
        }
        finally
        {
            guard.AllowInference(false);
        }
        var elapsed = new RunTiming(AgentElapsed: Stopwatch.GetElapsedTime(started));
        using var audit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        audit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var events = await session.GetEventsAsync(audit.Token);
            var tools = SdkRuntimeGate.ToolNames;
            if (guard.AdmittedInference && reply is not null
                && SdkSlugifyRun.ObserveTurn(events, reply, request.Prompt, request.Configuration.Strategy.ModelId!, tools, [])
                    is { Terminal: true, ModelMismatch: false }
                && SdkSlugifyRun.CountProviderHostedTools(events) == 0 && SdkSlugifyRun.CountNonHostToolRequests(events, tools) == 0)
            {
                return new(RunOutcome.Finished, Timing: elapsed);
            }
            return new(RunOutcome.Error, Timing: elapsed, Diagnostic: "The terminal response or tool and model restrictions were not verified.");
        }
        catch (Exception exception) when (exception is OperationCanceledException || ComparisonPreflight.IsInfrastructure(exception))
        {
            return new(cancellationToken.IsCancellationRequested ? RunOutcome.Cancelled : RunOutcome.Error,
                Timing: elapsed, Diagnostic: "The agent turn could not be audited.");
        }
    }

    private static async Task<string> AbortAsync(CopilotSession session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
#pragma warning disable MCPSDK001
            return (await session.Rpc.AbortAsync(cancellationToken: timeout.Token).WaitAsync(timeout.Token)).Success
                ? "acknowledged" : "rejected";
#pragma warning restore MCPSDK001
        }
        catch (Exception exception) when (exception is OperationCanceledException || ComparisonPreflight.IsInfrastructure(exception))
        {
            return "unverified";
        }
    }

    private static string? Join(string? first, string? second) => first is null ? second : second is null ? first : $"{first} {second}";
}
