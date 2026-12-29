using System.Collections.Immutable;

namespace ComparisonCore;

public sealed class ComparisonWorkflow(string historyDirectory, IRunExecutor executor, IRunEvaluator evaluator,
    ISingleRunPreflight? preflight = null) : IDisposable
{
    private readonly ComparisonHistory _history = new(historyDirectory);
    private readonly SemaphoreSlim _execution = new(1, 1);
    private sealed record PendingReview(Guid? ComparisonId = null);
    private PendingReview? _pendingReview;
    private bool _disposed;

    public Comparison CreateComparison(IEnumerable<TaskDefinition> tasks, IEnumerable<Configuration> configurations, int repetitions = 3)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (preflight is not null)
        {
            throw new ComparisonBlockedException("Prepare and review a single Run before starting a Comparison.");
        }
        return SaveComparison(new(Guid.NewGuid(), [.. tasks], [.. configurations], repetitions));
    }

    public async Task<Comparison> PrepareSingleRunAsync(SingleRunDraft draft, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (preflight is null)
        {
            throw new ComparisonBlockedException("Single-Run preflight is not configured.");
        }

        await _execution.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var preparing = new PendingReview();
            Interlocked.Exchange(ref _pendingReview, preparing);
            var prepared = await preflight.PrepareAsync(draft, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (prepared.Task.RunTimeout != TimeSpan.FromMinutes(10) || prepared.Task.Checks.IsDefaultOrEmpty
                || prepared.Task.Checks.Length != 1
                || string.IsNullOrWhiteSpace(prepared.Task.RepositoryPath)
                || string.IsNullOrWhiteSpace(prepared.Task.BaselineIdentity)
                || string.IsNullOrWhiteSpace(prepared.Task.Prompt)
                || string.IsNullOrWhiteSpace(prepared.Task.Checks[0].Command)
                || prepared.Configuration.Strategy is not { Kind: ModelStrategyKind.Fixed, ModelId: { Length: > 0 } })
            {
                throw new ComparisonBlockedException("Preflight did not produce one pinned, fixed-strategy Run with a protected check.");
            }

            var comparison = SaveComparison(new(Guid.NewGuid(), [prepared.Task], [prepared.Configuration], 1,
                RequiresPreflight: true));
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _pendingReview, new(comparison.Id), preparing), preparing))
            {
                throw new ComparisonBlockedException("The draft changed during preflight. Review the new inputs.");
            }
            return comparison;
        }
        finally
        {
            _execution.Release();
        }
    }

    public void DiscardSingleRunReview() => Interlocked.Exchange(ref _pendingReview, null);

    private Comparison SaveComparison(Comparison comparison)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(comparison.Repetitions, "repetitions");
        if (comparison.Tasks.IsEmpty || comparison.Configurations.IsEmpty)
        {
            throw new ArgumentException("A Comparison requires at least one Task and Configuration.");
        }
        ValidateIds(comparison.Tasks.Select(task => task.Id));
        ValidateIds(comparison.Configurations.Select(configuration => configuration.Id));
        foreach (var task in comparison.Tasks)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(task.StartingCommit);
            ArgumentException.ThrowIfNullOrWhiteSpace(task.PreparedEnvironment);
            if (task.RunTimeout <= TimeSpan.Zero || task.EvaluationTimeout <= TimeSpan.Zero || task.Checks.IsDefault)
            {
                throw new ArgumentException("Tasks require positive timeouts and declared acceptance checks.", "tasks");
            }
            ValidateIds(task.Checks.Select(check => check.Id));
        }
        _ = comparison.PlannedRunCount;
        _history.Add(comparison);
        return comparison;
    }

    public Comparison GetComparison(Guid comparisonId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadComparison(comparisonId);
    }

    public ImmutableArray<Comparison> GetComparisons()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadComparisons();
    }

    public ImmutableArray<Run> GetRuns(Guid comparisonId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadRuns(comparisonId);
    }

    public RunArtifacts GetArtifacts(Guid runId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadArtifacts(runId);
    }

    /// <summary>Saves human review text on a terminal Run. Pass null to clear it.</summary>
    public void SetHumanReview(Guid runId, string? note)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (note is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(note);
        }
        _history.SetHumanReview(runId, note);
    }

    /// <summary>Starts the saved Comparison after the caller confirms its planned Run count.</summary>
    public async Task ExecuteAsync(Guid comparisonId, int confirmedRunCount, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _execution.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var comparison = _history.ReadComparison(comparisonId);
            cancellationToken.ThrowIfCancellationRequested();
            if (confirmedRunCount != comparison.PlannedRunCount)
            {
                throw new ArgumentException("The confirmed Run count must match the saved Comparison plan.", nameof(confirmedRunCount));
            }
            if (comparison.RequiresPreflight || preflight is not null)
            {
                var reviewed = Volatile.Read(ref _pendingReview);
                if (preflight is null || reviewed?.ComparisonId != comparison.Id)
                {
                    throw new ComparisonBlockedException("This Run has no current approval. Prepare and review it again.");
                }
                try
                {
                    await preflight.RevalidateAsync(new(comparison.Tasks.Single(), comparison.Configurations.Single()), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch
                {
                    Interlocked.CompareExchange(ref _pendingReview, null, reviewed);
                    throw;
                }
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _pendingReview, null, reviewed), reviewed))
                {
                    throw new ComparisonBlockedException("The reviewed plan changed before dispatch.");
                }
            }
            _history.StartComparison(comparisonId);

            int sequence = 0;
            foreach (var task in comparison.Tasks)
            {
                for (int repetition = 0; repetition < comparison.Repetitions; repetition++)
                {
                    int start = repetition % comparison.Configurations.Length;
                    for (int offset = 0; offset < comparison.Configurations.Length; offset++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int index = (int)(((long)start + offset) % comparison.Configurations.Length);
                        await ExecuteRunAsync(comparisonId, sequence++, repetition, task, comparison.Configurations[index],
                            comparison.RequiresPreflight, cancellationToken);
                    }
                }
            }
        }
        finally
        {
            _execution.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        if (!_execution.Wait(0))
        {
            throw new InvalidOperationException("Wait for Comparison execution to finish before disposing its history.");
        }
        _disposed = true;
        _history.Dispose();
        _execution.Release();
    }

    private async Task ExecuteRunAsync(Guid comparisonId, int sequence, int repetition, TaskDefinition task,
        Configuration configuration, bool prepared, CancellationToken token)
    {
        Run run = new(Guid.NewGuid(), comparisonId, sequence, repetition, task.Id, configuration.Id, RunOutcome.InProgress);
        _history.Add(run);
        try
        {
            var execution = await executor.ExecuteAsync(
                new(run.Id, task.StartingCommit, task.Prompt, task.PreparedEnvironment, task.RunTimeout, configuration,
                    task.RepositoryPath, task.BaselineIdentity, task.AgentEnvironment), token);
            if (execution.Outcome is not (RunOutcome.Finished or RunOutcome.Error or RunOutcome.TimedOut or RunOutcome.Cancelled))
            {
                throw new InvalidDataException("The executor returned no terminal Run outcome.");
            }
            bool canRetainArtifacts = !prepared || execution.Cleanup == CleanupStatus.Verified;
            run = run with
            {
                AgentOutcome = execution.Outcome, Usage = execution.Usage, Timing = execution.Timing,
                RuntimeUsage = execution.RuntimeUsage, Cleanup = execution.Cleanup ?? (prepared ? CleanupStatus.Unverified : null),
                Diagnostic = execution.Diagnostic,
                CandidateIdentity = canRetainArtifacts ? execution.CandidateIdentity : null
            };
            if (canRetainArtifacts && execution.Artifacts is { } artifacts)
            {
                _history.SaveArtifacts(run.Id, artifacts);
            }
            _history.Save(run);
            token.ThrowIfCancellationRequested();

            bool hasCandidate = execution.CandidateIdentity is not null && execution.CandidateArchive is { IsEmpty: false };
            if (execution.Outcome != RunOutcome.Cancelled && execution.Artifacts?.CodePatch is string patch
                && !task.Checks.IsEmpty && execution.Cleanup != CleanupStatus.Unverified
                && (!prepared || (execution.Cleanup == CleanupStatus.Verified && hasCandidate)))
            {
                var priorCleanup = run.Cleanup;
                if (prepared)
                {
                    run = run with { Cleanup = CleanupStatus.Unverified };
                    _history.Save(run);
                }
                try
                {
                    var reports = await evaluator.EvaluateAsync(
                        new(run.Id, task, patch, execution.CandidateIdentity, execution.CandidateArchive), token);
                    run = run with { Evaluation = EvaluationResult.FromReports(task.Checks, reports), Cleanup = priorCleanup };
                }
                catch (RunInfrastructureException exception)
                {
                    run = run with { Evaluation = new([], exception.Message), Cleanup = exception.Cleanup ?? priorCleanup };
                }
            }
            token.ThrowIfCancellationRequested();
            bool missingRequiredEvidence = prepared && execution.Outcome == RunOutcome.Finished
                && (execution.Artifacts?.CodePatch is null || !hasCandidate);
            _history.Save(run with
            {
                Outcome = (missingRequiredEvidence || run.Cleanup == CleanupStatus.Unverified)
                    && execution.Outcome != RunOutcome.Cancelled ? RunOutcome.Error : execution.Outcome,
                Diagnostic = missingRequiredEvidence && run.Diagnostic is null
                    ? "The Run ended without a verified candidate and code diff." : run.Diagnostic
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _history.Save(run with { Outcome = RunOutcome.Cancelled });
            throw;
        }
        catch (RunInfrastructureException exception)
        {
            _history.Save(run with
            {
                Outcome = RunOutcome.Error, Diagnostic = exception.Message,
                Cleanup = exception.Cleanup ?? (prepared ? CleanupStatus.Unverified : null)
            });
        }
    }

    private static void ValidateIds(IEnumerable<string> ids)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                throw new ArgumentException("Task, Configuration, and acceptance check IDs must be nonempty and unique within their lists.");
            }
        }
    }
}
