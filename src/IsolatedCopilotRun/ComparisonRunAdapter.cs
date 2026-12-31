using System.Diagnostics;
using System.Text;
using ComparisonCore;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

/// <summary>The submitted agent turn of a verified session; the seam that maps a turn to its Run outcome.</summary>
internal interface IAgentTurn
{
    Task<AssistantMessageEvent?> SendAndWaitAsync(string prompt, TimeSpan timeout, CancellationToken cancellationToken);
    Task<IReadOnlyList<SessionEvent>> GetEventsAsync(CancellationToken cancellationToken);
    Task<bool> AbortAsync(CancellationToken cancellationToken);
}

public sealed class ComparisonRunAdapter(ComparisonPreflight preflight) : IRunExecutor, IRunEvaluator
{
    public ExecutionResult? RecoverTelemetry(Guid runId) => SdkUsageEvidence.ReadComparisonJournal(
        new RunPaths(Path.Combine(RunPaths.RunsRoot, $"comparison-{runId:N}")).Evidence, preflight.ContainsCredential);

    public void DeleteRetainedEvidence(Guid runId) => DeleteRetainedEvidence(RunPaths.RunsRoot, runId);

    internal static void DeleteRetainedEvidence(string runsRoot, Guid runId)
    {
        var paths = new RunPaths(Path.Combine(runsRoot, $"comparison-{runId:N}"));
        foreach (string directory in new[] { runsRoot, paths.Root, paths.Evidence })
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(directory);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                throw new IOException("Local evidence deletion requires a regular Run directory.");
            }
        }
        Directory.Delete(paths.Evidence, recursive: true);
    }

    public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
    {
        ExecutionResult? agent = null;
        SdkUsageEvidence? usage = null;
        RunArtifacts? artifacts = null;
        byte[]? archive = null;
        string? candidateIdentity = null;
        string? captureFailure = null;
        bool executorLost = false;
        string? response = null;
        // Until the session's evidence store is known, every response is treated as secret-bearing and withheld.
        Func<string?, bool> containsSecret = _ => true;
        // Cancelled with the Run or at its deadline, so no further host tool call reaches the executor.
        using var toolStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                    (agent, response) = await SubmitAsync(new SessionTurn(session), guard, request, toolStop, cancellationToken);
                },
                cancellationToken, async (executor, evidence, token) =>
                {
                    containsSecret = value => value is not null && evidence.ContainsSecret(value);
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
                }, runTimeout: request.Timeout, events: request.Events, toolStop: toolStop.Token, configuration: request.Configuration);
            if (agent is null)
            {
                throw new RunInfrastructureException("The approved Run did not reach submission.", CleanupStatus.Verified);
            }
            return WithTelemetry(agent) with
            {
                Cleanup = CleanupStatus.Verified,
                Artifacts = RetainResponse(artifacts, response, containsSecret),
                CandidateIdentity = candidateIdentity,
                CandidateArchive = archive,
                Diagnostic = Join(agent.Diagnostic, captureFailure is not null && agent.Outcome == RunOutcome.TimedOut && executorLost
                    ? captureFailure + " A tool call stopped at the execution limit ends its executor, so no candidate remains."
                    : captureFailure)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WithTelemetry(new(RunOutcome.Cancelled, Timing: agent?.Timing, Cleanup: CleanupStatus.Verified));
        }
        catch (RunInfrastructureException exception)
        {
            return WithTelemetry(new(agent?.Outcome ?? (cancellationToken.IsCancellationRequested ? RunOutcome.Cancelled : RunOutcome.Error),
                Timing: agent?.Timing, Cleanup: exception.Cleanup, Diagnostic: Join(agent?.Diagnostic, exception.Message)));
        }
        catch (Exception exception) when (exception is ComparisonBlockedException || ComparisonPreflight.IsInfrastructure(exception))
        {
            return WithTelemetry(new(RunOutcome.Error, Timing: agent?.Timing, Cleanup: CleanupStatus.Verified,
                Diagnostic: $"The approved Run could not start ({exception.GetType().Name})."));
        }

        ExecutionResult WithTelemetry(ExecutionResult result) => usage?.WithTelemetry(result) ?? result;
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

    internal const int MaxTranscriptCharacters = 64 * 1024;

    /// <summary>
    /// Keeps the agent's final response as the Run transcript beside the captured patch. The text is evidence only and is
    /// never applied to the project; a response containing a registered secret is withheld, and a long one is truncated.
    /// </summary>
    internal static RunArtifacts? RetainResponse(RunArtifacts? artifacts, string? response, Func<string?, bool> containsSecret)
    {
        if (response is null)
        {
            return artifacts;
        }
        string transcript = containsSecret(response) ? "[Agent response withheld: it contained a secret.]"
            : response.Length > MaxTranscriptCharacters ? response[..TruncationLength(response)] + "[truncated]" : response;
        return (artifacts ?? new()) with { Transcript = transcript };
    }

    // Never split a surrogate pair: a lone high surrogate cannot be written as UTF-8 evidence.
    private static int TruncationLength(string response) =>
        char.IsHighSurrogate(response[MaxTranscriptCharacters - 1]) ? MaxTranscriptCharacters - 1 : MaxTranscriptCharacters;

    internal static async Task<(ExecutionResult Result, string? Response)> SubmitAsync(IAgentTurn session, InferenceGuard guard,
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
            return (new(outcome, Timing: timing, Diagnostic: $"Agent attempt ended ({exception.GetType().Name}); abort {abort}."), null);
        }
        finally
        {
            guard.AllowInference(false);
            toolStop.Cancel();
        }
        var elapsed = new RunTiming(AgentElapsed: Stopwatch.GetElapsedTime(started));
        using var audit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        audit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var events = await session.GetEventsAsync(audit.Token);
            var tools = SdkRuntimeGate.SessionTools(request.Configuration).ToArray();
            if (guard.AdmittedInference && reply is not null
                && SdkSlugifyRun.ObserveTurn(events, reply, request.Prompt, request.Configuration.Strategy.ModelId!, tools, [])
                    is { Terminal: true, ModelMismatch: false }
                && SdkSlugifyRun.CountProviderHostedTools(events) == 0 && SdkSlugifyRun.CountNonHostToolRequests(events, tools) == 0)
            {
                return (new(RunOutcome.Finished, Timing: elapsed), reply.Data.Content);
            }
            return (new(RunOutcome.Error, Timing: elapsed, Diagnostic: "The terminal response or tool and model restrictions were not verified."),
                null);
        }
        catch (Exception exception) when (exception is OperationCanceledException || ComparisonPreflight.IsInfrastructure(exception))
        {
            return (new(cancellationToken.IsCancellationRequested ? RunOutcome.Cancelled : RunOutcome.Error,
                Timing: elapsed, Diagnostic: "The agent turn could not be audited."), null);
        }
    }

    private static async Task<string> AbortAsync(IAgentTurn session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            return await session.AbortAsync(timeout.Token).WaitAsync(timeout.Token) ? "acknowledged" : "rejected";
        }
        catch (Exception exception) when (exception is OperationCanceledException || ComparisonPreflight.IsInfrastructure(exception))
        {
            return "unverified";
        }
    }

    private sealed class SessionTurn(CopilotSession session) : IAgentTurn
    {
        public Task<AssistantMessageEvent?> SendAndWaitAsync(string prompt, TimeSpan timeout, CancellationToken cancellationToken) =>
            session.SendAndWaitAsync(prompt, timeout, cancellationToken);

        public async Task<IReadOnlyList<SessionEvent>> GetEventsAsync(CancellationToken cancellationToken) =>
            [.. await session.GetEventsAsync(cancellationToken)];

#pragma warning disable MCPSDK001
        public async Task<bool> AbortAsync(CancellationToken cancellationToken) =>
            (await session.Rpc.AbortAsync(cancellationToken: cancellationToken)).Success;
#pragma warning restore MCPSDK001
    }

    private static string? Join(string? first, string? second) => first is null ? second : second is null ? first : $"{first} {second}";
}
