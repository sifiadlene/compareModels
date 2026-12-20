using System.Collections.Immutable;

namespace ComparisonCore;

public sealed class ComparisonWorkflow(string historyDirectory, IRunExecutor executor, IRunEvaluator evaluator) : IDisposable
{
    private readonly ComparisonHistory _history = new(historyDirectory);
    private readonly SemaphoreSlim _execution = new(1, 1);
    private bool _disposed;

    public Comparison CreateComparison(IEnumerable<TaskDefinition> tasks, IEnumerable<Configuration> configurations, int repetitions = 3)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(repetitions);
        var comparison = new Comparison(Guid.NewGuid(), [.. tasks], [.. configurations], repetitions);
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
                throw new ArgumentException("Tasks require positive timeouts and declared acceptance checks.", nameof(tasks));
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
                        await ExecuteRunAsync(comparisonId, sequence++, repetition, task, comparison.Configurations[index], cancellationToken);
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
        Configuration configuration, CancellationToken token)
    {
        Run run = new(Guid.NewGuid(), comparisonId, sequence, repetition, task.Id, configuration.Id, RunOutcome.InProgress);
        _history.Add(run);
        try
        {
            var execution = await executor.ExecuteAsync(
                new(run.Id, task.StartingCommit, task.Prompt, task.PreparedEnvironment, task.RunTimeout, configuration), token);
            if (execution.Outcome is not (RunOutcome.Finished or RunOutcome.Error or RunOutcome.TimedOut or RunOutcome.Cancelled))
            {
                throw new InvalidDataException("The executor returned no terminal Run outcome.");
            }
            run = run with
            {
                AgentOutcome = execution.Outcome, Usage = execution.Usage, Timing = execution.Timing,
                RuntimeUsage = execution.RuntimeUsage
            };
            if (execution.Artifacts is { } artifacts)
            {
                _history.SaveArtifacts(run.Id, artifacts);
            }
            _history.Save(run);
            token.ThrowIfCancellationRequested();

            if (execution.Artifacts?.CodePatch is string patch && !task.Checks.IsEmpty)
            {
                var reports = await evaluator.EvaluateAsync(new(run.Id, task, patch), token);
                run = run with { Evaluation = EvaluationResult.FromReports(task.Checks, reports) };
            }
            token.ThrowIfCancellationRequested();
            _history.Save(run with { Outcome = execution.Outcome });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _history.Save(run with { Outcome = RunOutcome.Cancelled });
            throw;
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
