using System.Collections.Immutable;
using Xunit;

namespace ComparisonCore.Tests;

public sealed class ComparisonWorkflowTests : IDisposable
{
    private readonly string _history = Directory.CreateTempSubdirectory("comparison-core-").FullName;

    [Fact]
    public async Task DefaultRepetitionsRotateEachTaskWithoutOverlapOrRetry()
    {
        var requests = new List<ExecutionRequest>();
        int active = 0;
        var executor = new Executor(async (request, _) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            await Task.Yield();
            requests.Add(request);
            Interlocked.Decrement(ref active);
            return new(requests.Count == 1 ? RunOutcome.Error : RunOutcome.Finished);
        });
        using var workflow = new ComparisonWorkflow(_history, executor, NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("one"), NewTask("two")], [Config("a"), Config("b"), Config("c")]);
        Assert.Equal(18, comparison.PlannedRunCount);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        string[] rotated = ["a", "b", "c", "b", "c", "a", "c", "a", "b"];
        Assert.Equal(rotated.Concat(rotated), requests.Select(request => request.Configuration.Id));
        Assert.Equal(Enumerable.Repeat("commit-one", 9).Concat(Enumerable.Repeat("commit-two", 9)),
            requests.Select(request => request.StartingCommit));
        Assert.Equal(18, requests.Select(request => request.RunId).Distinct().Count());
        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(requests.Select(request => request.RunId), runs.Select(run => run.Id));
        Assert.Equal(RunOutcome.Error, runs[0].Outcome);
        Assert.All(runs[1..], run => Assert.Equal(RunOutcome.Finished, run.Outcome));
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount));
        Assert.Equal(18, requests.Count);
    }

    [Fact]
    public async Task MismatchedConfirmationDoesNotStartComparisonOrDispatchRuns()
    {
        int dispatches = 0;
        var executor = new Executor((_, _) =>
        {
            dispatches++;
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished));
        });
        using var workflow = new ComparisonWorkflow(_history, executor, NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a"), Config("b")], repetitions: 2);

        await Assert.ThrowsAsync<ArgumentException>("confirmedRunCount",
            () => workflow.ExecuteAsync(comparison.Id, confirmedRunCount: 6));
        Assert.Equal(0, dispatches);
        Assert.Empty(workflow.GetRuns(comparison.Id));

        await workflow.ExecuteAsync(comparison.Id, confirmedRunCount: 4);
        Assert.Equal(4, dispatches);
    }

    [Fact]
    public async Task PreparedComparisonDefaultsToThreeRotatedRepetitionsFromOnePreparedState()
    {
        var requests = new List<ExecutionRequest>();
        int active = 0, revalidations = 0;
        var executor = new Executor(async (request, _) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            await Task.Yield();
            requests.Add(request);
            Interlocked.Decrement(ref active);
            return new(requests.Count switch { 1 => RunOutcome.Error, 2 => RunOutcome.Cancelled, _ => RunOutcome.Finished },
                Artifacts: new($"patch {requests.Count}"), Cleanup: CleanupStatus.Verified,
                CandidateIdentity: $"candidate {requests.Count}", CandidateArchive: "archive"u8.ToArray());
        });
        using var workflow = new ComparisonWorkflow(_history, executor, Evaluate(_ => [new("acceptance", 0)]),
            new Preflight(Prepare, _ => revalidations++));
        var draft = new ComparisonDraft(Draft.Task, [new("a", new(ModelStrategyKind.Fixed, "model-a")), new("b", new(ModelStrategyKind.Auto, null))]);

        var comparison = await workflow.PrepareComparisonAsync(draft);
        Assert.Equal((3, 6), (comparison.Repetitions, comparison.PlannedRunCount));
        Assert.Empty(requests);
        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        Assert.Equal(1, revalidations);
        Assert.Equal(["a", "b", "b", "a", "a", "b"], requests.Select(request => request.Configuration.Id));
        Assert.All(requests, request => Assert.Equal((PinnedImage, "prepared-state", "pinned-commit"),
            (request.PreparedEnvironment, request.PreparedState, request.StartingCommit)));
        Assert.Equal(6, requests.Select(request => request.RunId).Distinct().Count());
        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(requests.Select(request => request.RunId), runs.Select(run => run.Id));
        Assert.Equal([0, 0, 1, 1, 2, 2], runs.Select(run => run.Repetition));
        Assert.Equal(Assert.Single(workflow.GetSavedTasks()).Id.ToString(), Assert.Single(runs.Select(run => run.TaskId).Distinct()));
        Assert.Equal([RunOutcome.Error, RunOutcome.Cancelled, .. Enumerable.Repeat(RunOutcome.Finished, 4)], runs.Select(run => run.Outcome));
        Assert.Equal(Enumerable.Range(1, 6).Select(n => $"patch {n}"), runs.Select(run => workflow.GetArtifacts(run.Id).CodePatch));
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(comparison.Id, 6));
        Assert.Equal(6, requests.Count);
    }

    [Fact]
    public async Task SelectedSavedTasksEachRunTheirOwnPreparedStateForTheChosenCount()
    {
        var requests = new List<ExecutionRequest>();
        var revalidated = new List<string>();
        Action<PreparedComparison> revalidate = run => revalidated.Add(run.Task.Id);
        using var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(new ExecutionResult(RunOutcome.Finished, Cleanup: CleanupStatus.Verified));
            }), NoEvaluation,
            new Preflight(draft => Prepare(draft, Ready() with { PreparedState = $"state {draft.Task.Prompt}" }),
                run => revalidate(run)));
        await workflow.PrepareComparisonAsync(Draft);
        var first = Assert.Single(workflow.GetSavedTasks());
        var draft = new ComparisonDraft(Draft.Task with { Prompt = "Second" },
            [new("a", new(ModelStrategyKind.Fixed, "model-a")), new("b", new(ModelStrategyKind.Fixed, "model-b"))],
            Repetitions: 2, OtherTasks: [first.Id]);

        var discarded = await workflow.PrepareComparisonAsync(draft);
        revalidate = run =>
        {
            revalidated.Add(run.Task.Id);
            if (revalidated.Count == 2)
            {
                workflow.DiscardReview();
            }
        };
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(discarded.Id, 8));
        Assert.Empty(workflow.GetRuns(discarded.Id));

        revalidated.Clear();
        revalidate = run => revalidated.Add(run.Task.Id);
        var secondId = workflow.GetSavedTasks().Single(task => task.Id != first.Id).Id;
        var comparison = await workflow.PrepareComparisonAsync(draft, secondId);
        string second = secondId.ToString();
        Assert.Equal(2, workflow.GetSavedTasks().Length);
        Assert.Equal([second, first.Id.ToString()], comparison.Tasks.Select(task => task.Id));
        Assert.Equal(8, comparison.PlannedRunCount);
        await workflow.ExecuteAsync(comparison.Id, 8);

        Assert.Equal([second, first.Id.ToString()], revalidated);
        string[] rotated = ["a", "b", "b", "a"];
        Assert.Equal(rotated.Concat(rotated), requests.Select(request => request.Configuration.Id));
        Assert.Equal(Enumerable.Repeat("state Second", 4).Concat(Enumerable.Repeat("state Implement the sample", 4)),
            requests.Select(request => request.PreparedState));
        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(Enumerable.Repeat(second, 4).Concat(Enumerable.Repeat(first.Id.ToString(), 4)), runs.Select(run => run.TaskId));
        Assert.All(runs, run => Assert.Equal(RunOutcome.Finished, run.AgentOutcome));
    }

    [Fact]
    public async Task InvalidRepetitionsOrTaskSelectionsAreRefusedWithoutARun()
    {
        int prepares = 0;
        bool failOthers = false;
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft =>
        {
            prepares++;
            return failOthers && draft.Task.Prompt == Draft.Task.Prompt
                ? throw new ComparisonBlockedException("The repository is unavailable.") : Prepare(draft);
        }));
        await workflow.PrepareComparisonAsync(Draft);
        var saved = Assert.Single(workflow.GetSavedTasks());
        var edited = Draft with { Task = Draft.Task with { Prompt = "Edited" } };

        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(edited with { Repetitions = 0 }));
        await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
            workflow.PrepareComparisonAsync(edited with { Repetitions = 501, OtherTasks = [saved.Id] }));
        await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
            workflow.PrepareComparisonAsync(edited with { OtherTasks = [saved.Id, saved.Id] }));
        await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
            workflow.PrepareComparisonAsync(Draft with { OtherTasks = [saved.Id] }, saved.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            workflow.PrepareComparisonAsync(edited with { OtherTasks = [Guid.NewGuid()] }));
        Assert.Equal(1, prepares);

        failOthers = true;
        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
            workflow.PrepareComparisonAsync(edited with { OtherTasks = [saved.Id] }));
        Assert.Contains($"Saved Task {saved.Id} was refused: The repository is unavailable.", refusal.Message);
        Assert.Equal(PreparationStatus.Blocked, workflow.GetSavedTask(saved.Id).Preparation.Status);
        Assert.Single(workflow.GetComparisons());
        Assert.Equal(2, workflow.GetSavedTasks().Length);
    }

    [Fact]
    public async Task UnexpectedFailureKeepsEveryScheduledRunInspectableWithoutRetry()
    {
        Guid id;
        int dispatches = 0;
        using (var workflow = new ComparisonWorkflow(_history, new Executor((_, _) => ++dispatches == 2
                ? throw new IOException("Simulate a host failure during the second Run.")
                : Task.FromResult(new ExecutionResult(RunOutcome.Finished))), NoEvaluation))
        {
            var comparison = workflow.CreateComparison([NewTask("t")], [Config("a"), Config("b")], repetitions: 2);
            id = comparison.Id;
            await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(id, 4));
            Assert.Equal([RunOutcome.Finished, RunOutcome.Interrupted, RunOutcome.Error, RunOutcome.Error],
                workflow.GetRuns(id).Select(run => run.Outcome));
        }

        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var runs = restarted.GetRuns(id);
        Assert.Equal([0, 1, 2, 3], runs.Select(run => run.Sequence));
        Assert.Equal([RunOutcome.Finished, RunOutcome.Interrupted, RunOutcome.Error, RunOutcome.Error], runs.Select(run => run.Outcome));
        Assert.All(runs[2..], run => Assert.Contains("Not started", run.Diagnostic));
        Assert.Equal(["a", "b", "b", "a"], runs.Select(run => run.ConfigurationId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ExecuteAsync(id, 4));
        Assert.Equal(2, dispatches);
    }

    [Fact]
    public async Task FailureAfterCancellationStillEndsTheCurrentRun()
    {
        using var cancellation = new CancellationTokenSource();
        using var workflow = new ComparisonWorkflow(_history, new Executor((_, _) =>
        {
            cancellation.Cancel();
            throw new IOException("The executor failed while cancelling.");
        }), NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a"), Config("b")], repetitions: 1);

        await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(comparison.Id, 2, cancellation.Token));

        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal([RunOutcome.Interrupted, RunOutcome.Error], runs.Select(run => run.Outcome));
        Assert.Contains("Not started", runs[1].Diagnostic);
    }

    [Fact]
    public async Task RestartRecordsScheduledRunsThatAStoppedAppNeverReached()
    {
        Guid id;
        string database = Path.Combine(_history, "history.sqlite");
        using (var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
            {
                if (request.Configuration.Id == "b")
                {
                    // Simulate the host stopping: nothing more can be written once this Run has started.
                    File.SetAttributes(database, FileAttributes.ReadOnly);
                    throw new IOException("The host stopped.");
                }
                return Task.FromResult(new ExecutionResult(RunOutcome.Finished));
            }), NoEvaluation))
        {
            id = workflow.CreateComparison([NewTask("t")], [Config("a"), Config("b")], repetitions: 2).Id;
            await Assert.ThrowsAnyAsync<Exception>(() => workflow.ExecuteAsync(id, 4));
        }
        File.SetAttributes(database, FileAttributes.Normal);

        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var runs = restarted.GetRuns(id);
        Assert.Equal([0, 1, 2, 3], runs.Select(run => run.Sequence));
        Assert.Equal([RunOutcome.Finished, .. Enumerable.Repeat(RunOutcome.Interrupted, 3)], runs.Select(run => run.Outcome));
        Assert.Equal(["a", "b", "b", "a"], runs.Select(run => run.ConfigurationId));
        Assert.Equal([0, 0, 1, 1], runs.Select(run => run.Repetition));
        Assert.All(runs[2..], run => Assert.Contains("Not started", run.Diagnostic));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ExecuteAsync(id, 4));
    }

    [Fact]
    public async Task PreparationQueuedBehindARunCannotOutliveADiscard()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int dispatches = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor(async (_, _) =>
        {
            dispatches++;
            started.TrySetResult();
            await release.Task;
            return new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified);
        }), NoEvaluation, new Preflight(Prepare));
        var running = await workflow.PrepareComparisonAsync(Draft);
        var execution = workflow.ExecuteAsync(running.Id, 1);
        await started.Task;

        var queued = workflow.PrepareComparisonAsync(Draft with { Task = Draft.Task with { Prompt = "Queued" } });
        Assert.False(queued.IsCompleted);
        workflow.DiscardReview();
        release.SetResult();
        await execution;

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => queued);
        Assert.Contains("changed during preflight", refusal.Message);
        var unapproved = workflow.GetComparisons().Single(comparison => comparison.Id != running.Id);
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(unapproved.Id, 1));
        Assert.Equal(1, dispatches);
    }

    [Theory]
    [InlineData("A prepared image is missing.")]
    [InlineData("Blocked task networking could not be verified.")]
    [InlineData("The acceptance command could not launch.")]
    public async Task PreflightRefusalCannotCreateAnApprovableRun(string reason)
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(_ => throw new ComparisonBlockedException(reason)));

        var failure = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(Draft));
        Assert.Equal(reason, failure.Message);
        Assert.Empty(workflow.GetComparisons());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardedOrReplacedReviewNeverDispatches(bool replace)
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(Prepare));
        var first = await workflow.PrepareComparisonAsync(Draft);
        if (replace)
        {
            await workflow.PrepareComparisonAsync(Draft with { Task = Draft.Task with { Prompt = "Edited after review" } });
        }
        else
        {
            workflow.DiscardReview();
        }

        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(first.Id, 1));
        Assert.Empty(workflow.GetRuns(first.Id));
    }

    [Fact]
    public async Task FailedLatePreflightInvalidatesTheReviewEvenIfReadinessReturns()
    {
        bool ready = false;
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(Prepare, _ =>
            {
                if (!ready)
                {
                    throw new ComparisonBlockedException("The prepared image identity changed.");
                }
            }));
        var comparison = await workflow.PrepareComparisonAsync(Draft);
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(comparison.Id, 1));
        ready = true;
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(comparison.Id, 1));
        Assert.Empty(workflow.GetRuns(comparison.Id));
    }

    [Fact]
    public async Task ReopenedTaskKeepsItsInputsPreparationAndPreparedStartingState()
    {
        var draft = Draft with { Task = Draft.Task with { Limits = new(TimeSpan.FromMinutes(10)) } };
        var requests = new List<ExecutionRequest>();
        Guid comparisonId;
        using (var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
            }), NoEvaluation, new Preflight(Prepare)))
        {
            comparisonId = (await workflow.PrepareComparisonAsync(draft)).Id;
            await workflow.ExecuteAsync(comparisonId, 1);
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var saved = Assert.Single(reopened.GetSavedTasks());
        Assert.Equal(saved.Preparation, reopened.GetSavedTask(saved.Id).Preparation);
        Assert.Equal((draft.Task.RepositoryPath, "pinned-commit", draft.Task.Prompt, draft.Task.Packages, draft.Task.SetupCommand,
            draft.Task.AcceptanceCommand, draft.Task.Limits), (saved.Draft.RepositoryPath, saved.Draft.Commit, saved.Draft.Prompt,
            saved.Draft.Packages, saved.Draft.SetupCommand, saved.Draft.AcceptanceCommand, saved.Draft.Limits));
        Assert.Equal(draft.Task.AcceptanceArguments, saved.Draft.AcceptanceArguments, StringComparer.Ordinal);
        Assert.Equal(Ready(), saved.Preparation);
        var request = Assert.Single(requests);
        Assert.Equal((PinnedImage, "prepared-state", "pinned-commit"),
            (request.PreparedEnvironment, request.PreparedState, request.StartingCommit));
        var task = Assert.Single(reopened.GetComparison(comparisonId).Tasks);
        Assert.Equal((draft.Task.SetupCommand, "prepared-state"), (task.SetupCommand, task.PreparedState));
    }

    [Fact]
    public async Task MutableImageReferenceIsRefusedAndASavedTaskKeepsItsResolvedDigest()
    {
        const string rebuilt = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
            + "@sha256:4444444444444444444444444444444444444444444444444444444444444444";
        string environment = "python:3.12";
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(draft => Prepare(draft, Ready(environment))));

        var tagged = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(Draft));
        Assert.Contains("immutable digest", tagged.Message);
        Assert.Empty(workflow.GetComparisons());
        Assert.Equal(PreparationStatus.Blocked, Assert.Single(workflow.GetSavedTasks()).Preparation.Status);

        environment = PinnedImage;
        await workflow.PrepareComparisonAsync(Draft);
        var saved = workflow.GetSavedTasks()[0];
        environment = rebuilt;
        var changed = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(Draft, saved.Id));
        Assert.Contains("retained image", changed.Message);
        Assert.Equal(PinnedImage, workflow.GetSavedTask(saved.Id).Preparation.Environment);
        Assert.Single(workflow.GetComparisons());
    }

    [Fact]
    public async Task CredentialBearingDraftIsNeverSaved()
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(_ => throw new UnsafeDraftException("The draft contains the configured Copilot credential.")));

        await Assert.ThrowsAsync<UnsafeDraftException>(() => workflow.PrepareComparisonAsync(Draft));
        Assert.Empty(workflow.GetSavedTasks());
    }

    [Fact]
    public async Task ReopenedTaskReusesItsResolvedCommitImageAndPreparedState()
    {
        const string rebuilt = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
            + "@sha256:4444444444444444444444444444444444444444444444444444444444444444";
        var reviews = new List<ComparisonDraft>();
        Func<ComparisonDraft, PreparedComparison> next = Prepare;
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft =>
        {
            reviews.Add(draft);
            return next(draft);
        }));
        await workflow.PrepareComparisonAsync(Draft);
        var saved = Assert.Single(workflow.GetSavedTasks());
        Assert.Equal("pinned-commit", saved.Draft.Commit);
        Assert.Null(reviews[0].RetainedState);

        next = _ => throw new ComparisonBlockedException("The repository is temporarily unavailable.");
        var reopened = Draft with { Task = saved.Draft with { Packages = " python3  " } };
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(reopened, saved.Id));
        Assert.Equal("prepared-state", reviews[1].RetainedState);
        var blocked = workflow.GetSavedTask(saved.Id).Preparation;
        Assert.Equal((PreparationStatus.Blocked, PinnedImage, "prepared-state"), (blocked.Status, blocked.Environment, blocked.PreparedState));

        next = draft => Prepare(draft, Ready(rebuilt));
        var changed = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(reopened, saved.Id));
        Assert.Contains("retained image", changed.Message);
        next = draft => Prepare(draft, Ready() with { PreparedState = "regenerated-state" });
        var regenerated = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(reopened, saved.Id));
        Assert.Contains("retained starting state", regenerated.Message);
        Assert.Equal(PreparationStatus.Blocked, workflow.GetSavedTask(saved.Id).Preparation.Status);
        Assert.Single(workflow.GetComparisons());
    }

    [Fact]
    public async Task SetupFailureIsRetainedOnTheTaskAndCannotCreateARun()
    {
        var failed = new TaskPreparation(PreparationStatus.SetupFailed, "Setup exited with status 2.", "pinned-commit", PinnedImage,
            SetupExitCode: 2);
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(_ => throw new TaskPreparationException(failed)));

        var refusal = await Assert.ThrowsAsync<TaskPreparationException>(() => workflow.PrepareComparisonAsync(Draft));
        Assert.Equal("Setup exited with status 2.", refusal.Message);
        Assert.Empty(workflow.GetComparisons());
        Assert.Equal(failed, Assert.Single(workflow.GetSavedTasks()).Preparation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BaselineFailureCanLaunchButAnUnrunnableEvaluatorBlocksWithItsReason(bool thrown)
    {
        var unrunnable = new TaskPreparation(PreparationStatus.EvaluatorUnavailable,
            "The protected Python launcher did not initialize. Add python3 to the Task packages.", "pinned-commit", PinnedImage,
            "prepared-state", 0);
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft => thrown
            ? throw new TaskPreparationException(unrunnable) : Prepare(draft, unrunnable)));

        var refusal = await Assert.ThrowsAnyAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(Draft));
        Assert.Contains(thrown ? "Add python3" : "baseline Evaluation did not complete", refusal.Message);
        Assert.Empty(workflow.GetComparisons());
        var saved = Assert.Single(workflow.GetSavedTasks());
        Assert.Null(saved.Preparation.BaselineExitCode);
        Assert.Equal(thrown ? PreparationStatus.EvaluatorUnavailable : PreparationStatus.Blocked, saved.Preparation.Status);

        using var failing = new ComparisonWorkflow(Path.Combine(_history, "failing"), NoExecution, NoEvaluation,
            new Preflight(draft => Prepare(draft, Ready(baselineExitCode: 1))));
        Assert.Equal(1, (await failing.PrepareComparisonAsync(Draft)).PlannedRunCount);
        Assert.Equal(1, Assert.Single(failing.GetSavedTasks()).Preparation.BaselineExitCode);
    }

    [Theory]
    [InlineData(2, null, 10)]
    [InlineData(null, 2048, 10)]
    [InlineData(null, null, 61)]
    public async Task LimitsThatTheRunCannotCarryBlockLaunch(int? cpu, int? memory, int minutes)
    {
        var draft = Draft with { Task = Draft.Task with { Limits = new(TimeSpan.FromMinutes(minutes), cpu, memory) } };
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(Prepare));

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(draft));
        Assert.Contains("limits", refusal.Message);
        Assert.Empty(workflow.GetComparisons());
        Assert.Equal(draft.Task.Limits, Assert.Single(workflow.GetSavedTasks()).Draft.Limits);
    }

    [Fact]
    public async Task ApprovedSingleRunUsesPinnedInputsAndReopensDifferentAgentAndCheckOutcomes()
    {
        Guid id;
        string? staging = null;
        int dispatches = 0;
        byte[] archive = "exact candidate"u8.ToArray();
        var executor = new Executor((request, _) =>
        {
            dispatches++;
            Assert.Equal("pinned-commit", request.StartingCommit);
            Assert.Equal(Draft.Task.RepositoryPath, request.RepositoryPath);
            Assert.Equal("pinned-baseline", request.BaselineIdentity);
            Assert.Equal("fixture-model", request.Configuration.Strategy.ModelId);
            staging = Directory.CreateDirectory(Path.Combine(_history, "disposable-work")).FullName;
            File.WriteAllText(Path.Combine(staging, "work.txt"), "staged change");
            var patch = File.ReadAllText(Path.Combine(staging, "work.txt"));
            Directory.Delete(staging, recursive: true);
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished, Artifacts: new(patch),
                Timing: new(AgentElapsed: TimeSpan.FromSeconds(3)), Cleanup: CleanupStatus.Verified,
                CandidateIdentity: "candidate", CandidateArchive: archive));
        });
        using (var workflow = new ComparisonWorkflow(_history, executor, Evaluate(request =>
        {
            Assert.Equal("candidate", request.CandidateIdentity);
            Assert.Equal(archive, request.CandidateArchive?.ToArray());
            Assert.Equal("staged change", request.CodePatch);
            return [new("acceptance", 1)];
        }), new Preflight(Prepare)))
        {
            var comparison = await workflow.PrepareComparisonAsync(Draft);
            id = comparison.Id;
            Assert.Equal(1, comparison.PlannedRunCount);
            Assert.Equal(0, dispatches);
            await workflow.ExecuteAsync(id, confirmedRunCount: 1);
            await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(id, 1));
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        Assert.Equal(1, dispatches);
        Assert.False(Directory.Exists(staging));
        var saved = Assert.Single(reopened.GetComparisons());
        Assert.True(saved.RequiresPreflight);
        Assert.Equal(Draft.Task.AcceptanceArguments, Assert.Single(Assert.Single(saved.Tasks).Checks).Arguments, StringComparer.Ordinal);
        var run = Assert.Single(reopened.GetRuns(id));
        Assert.Equal(RunOutcome.Finished, run.AgentOutcome);
        Assert.Equal(CleanupStatus.Verified, run.Cleanup);
        Assert.Equal(Correctness.Failed, run.Evaluation?.Correctness);
        Assert.Null(run.Usage);
        Assert.Equal(TimeSpan.FromSeconds(3), run.Timing?.AgentElapsed);
        Assert.Equal("staged change", reopened.GetArtifacts(run.Id).CodePatch);
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => reopened.ExecuteAsync(id, 1));
    }

    [Fact]
    public async Task CancelledSingleRunRetainsEvidenceWithoutStartingEvaluation()
    {
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Cancelled,
            Artifacts: new("partial diff"), Cleanup: CleanupStatus.Verified, CandidateIdentity: "partial")),
            NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Draft);
        await workflow.ExecuteAsync(comparison.Id, 1);

        var recorded = Assert.Single(workflow.GetRuns(comparison.Id));
        Assert.Equal(RunOutcome.Cancelled, recorded.Outcome);
        Assert.Null(recorded.Evaluation);
        Assert.Equal("partial diff", workflow.GetArtifacts(recorded.Id).CodePatch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishedSingleRunRequiresCandidateArchiveAndVerifiedCleanup(bool hasArchive)
    {
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished,
            Artifacts: new("diff"), Cleanup: hasArchive ? CleanupStatus.Unverified : CleanupStatus.Verified,
            Diagnostic: hasArchive ? "Release was not verified." : null,
            CandidateIdentity: "candidate", CandidateArchive: hasArchive ? "archive"u8.ToArray() : (ReadOnlyMemory<byte>?)null)),
            NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Draft);
        await workflow.ExecuteAsync(comparison.Id, 1);

        var run = Assert.Single(workflow.GetRuns(comparison.Id));
        Assert.Equal(RunOutcome.Finished, run.AgentOutcome);
        Assert.Equal(RunOutcome.Error, run.Outcome);
        Assert.Null(run.Evaluation);
        Assert.Contains(hasArchive ? "Release was not verified" : "verified candidate", run.Diagnostic);
        Assert.Equal(hasArchive ? null : "diff", workflow.GetArtifacts(run.Id).CodePatch);
    }

    [Fact]
    public async Task PersistsDeclaredInputsAndEvaluationApartFromAgentOutcome()
    {
        Guid id;
        RunArtifacts evidence = new("fake patch", "retained transcript");
        using (var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: evidence)),
            Evaluate(request =>
            {
                Assert.Equal("fake patch", request.CodePatch);
                Assert.True(request.Task.Checks[1].Withheld);
                return [new("build", 0), new("tests", 1,
                    """<testsuites><testsuite><testcase name="works"/><testcase name="fails"><failure/></testcase><testcase name="skipped"><skipped/></testcase></testsuite></testsuites>""")];
            })))
        {
            var comparison = workflow.CreateComparison(
                [NewTask("t", new("build", "build"), new("tests", "test", Withheld: true))],
                [Config("fixed")], repetitions: 1);
            id = comparison.Id;
            await workflow.ExecuteAsync(id, comparison.PlannedRunCount);
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var saved = reopened.GetComparison(id);
        Assert.Equal(1, saved.PlannedRunCount);
        Assert.Equal("commit-t", Assert.Single(saved.Tasks).StartingCommit);
        Assert.Equal("edit", Assert.Single(Assert.Single(saved.Configurations).Tools));
        var run = Assert.Single(reopened.GetRuns(id));
        Assert.Equal(RunOutcome.Finished, run.Outcome);
        var result = Assert.IsType<EvaluationResult>(run.Evaluation);
        Assert.Equal(EvaluationStatus.Completed, result.Status);
        Assert.Equal(Correctness.Failed, result.Correctness);
        Assert.Equal(CommandOutcome.Passed, result.Commands[0].Outcome);
        Assert.Empty(result.Commands[0].Tests);
        Assert.True(result.Commands[1].Withheld);
        Assert.Equal(1, result.Commands[1].ExitCode);
        Assert.Equal([TestOutcome.Passed, TestOutcome.Failed, TestOutcome.Skipped], result.Commands[1].Tests.Select(test => test.Outcome));
        Assert.Equal(evidence, reopened.GetArtifacts(run.Id));
    }

    [Fact]
    public async Task RecoveryPreservesEvidenceAndNeverDispatchesInterruptedComparisonAgain()
    {
        Guid id;
        Guid runId = Guid.Empty;
        using (var workflow = new ComparisonWorkflow(_history,
            Returns(new(RunOutcome.Finished, new(InputTokens: 12, IsPartial: true), new("", "checkpoint"),
                Cleanup: CleanupStatus.Verified, CandidateIdentity: "candidate", CandidateArchive: "archive"u8.ToArray())),
            Evaluate(request =>
            {
                runId = request.RunId;
                Assert.Throws<IOException>(() =>
                {
                    using var secondOwner = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
                });
                throw new IOException("Simulate a host failure before Evaluation completes.");
            }), new Preflight(Prepare)))
        {
            var comparison = await workflow.PrepareComparisonAsync(Draft);
            id = comparison.Id;
            await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(id, comparison.PlannedRunCount));
            Assert.Equal(RunOutcome.Interrupted, Assert.Single(workflow.GetRuns(id)).Outcome);
        }

        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var recovered = Assert.Single(restarted.GetRuns(id));
        Assert.Equal(runId, recovered.Id);
        Assert.Equal(RunOutcome.Interrupted, recovered.Outcome);
        Assert.Equal(RunOutcome.Finished, recovered.AgentOutcome);
        Assert.Equal(CleanupStatus.Unverified, recovered.Cleanup);
        Assert.Equal("checkpoint", restarted.GetArtifacts(recovered.Id).Transcript);
        Assert.Equal(12, recovered.Usage?.InputTokens);
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => restarted.ExecuteAsync(id, restarted.GetComparison(id).PlannedRunCount));
        Assert.Single(restarted.GetRuns(id));
    }

    [Fact]
    public async Task RecoveryKeepsAReportedModelAndWarningWithoutInventingUsage()
    {
        Guid comparisonId;
        using (var workflow = new ComparisonWorkflow(_history,
            new Executor((_, _) => throw new IOException("Execution stopped before returning a result.")), NoEvaluation))
        {
            var comparison = workflow.CreateComparison([NewTask("task")], [Config("a")], repetitions: 1);
            comparisonId = comparison.Id;
            await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(comparisonId, 1));
        }

        const string warning = "Saved usage evidence could not be fully recovered.";
        var executor = NoExecution with
        {
            Recovered = new(RunOutcome.Interrupted, ReportedModels: ["observed"], Diagnostic: warning)
        };
        using (var restarted = new ComparisonWorkflow(_history, executor, NoEvaluation))
        {
            var run = Assert.Single(restarted.GetRuns(comparisonId));
            Assert.Equal(RunOutcome.Interrupted, run.Outcome);
            Assert.Equal("observed", Assert.Single(run.Models!.ModelIds));
            Assert.Null(run.Usage);
            Assert.Equal(warning, run.Diagnostic);
        }
        using var reopenedAgain = new ComparisonWorkflow(_history, executor, NoEvaluation);
        Assert.Equal(warning, Assert.Single(reopenedAgain.GetRuns(comparisonId)).Diagnostic);
    }

    [Theory]
    [InlineData(false, null, CleanupStatus.Unverified, RunOutcome.Error)]
    [InlineData(false, CleanupStatus.Verified, CleanupStatus.Verified, RunOutcome.Error)]
    [InlineData(true, null, CleanupStatus.Verified, RunOutcome.Finished)]
    [InlineData(true, CleanupStatus.Unverified, CleanupStatus.Unverified, RunOutcome.Error)]
    public async Task InfrastructureFailuresRetainTheirDiagnosticAndCleanup(bool duringEvaluation,
        CleanupStatus? reported, CleanupStatus expectedCleanup, RunOutcome expectedOutcome)
    {
        const string diagnostic = "The isolated role could not finish setup.";
        var executor = duringEvaluation
            ? Returns(new(RunOutcome.Finished, Artifacts: new("diff"), Cleanup: CleanupStatus.Verified,
                CandidateIdentity: "candidate", CandidateArchive: "archive"u8.ToArray()))
            : new Executor((_, _) => throw new RunInfrastructureException(diagnostic, reported));
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, executor,
            duringEvaluation ? Evaluate(_ => throw new RunInfrastructureException(diagnostic, reported)) : NoEvaluation,
            new Preflight(Prepare)))
        {
            id = (await workflow.PrepareComparisonAsync(Draft)).Id;
            await workflow.ExecuteAsync(id, 1);
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var run = Assert.Single(reopened.GetRuns(id));
        Assert.Equal(expectedOutcome, run.Outcome);
        Assert.Equal(expectedCleanup, run.Cleanup);
        if (duringEvaluation)
        {
            Assert.Equal(RunOutcome.Finished, run.AgentOutcome);
            Assert.Equal(EvaluationStatus.InfrastructureFailure, run.Evaluation?.Status);
            Assert.Equal(diagnostic, run.Evaluation?.Diagnostic);
            Assert.Equal("diff", reopened.GetArtifacts(run.Id).CodePatch);
        }
        else
        {
            Assert.Null(run.AgentOutcome);
            Assert.Null(run.Evaluation);
            Assert.Equal(diagnostic, run.Diagnostic);
        }
    }

    [Fact]
    public async Task MissingInvalidOrSkippedChecksCannotReportPassingCorrectness()
    {
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: new(""))),
            Evaluate(_ => [new("unrunnable", null, Diagnostic: "runner unavailable"), new("malformed", 0, "<junk"),
                new("duplicate", 0), new("duplicate", 0), new("skipped", 0,
                    """<testsuite><testcase name="not run"><skipped/></testcase></testsuite>""")]));
        var comparison = workflow.CreateComparison(
            [NewTask("t", new("missing", "test"), new("unrunnable", "test"), new("malformed", "test"), new("duplicate", "test"), new("skipped", "test"))],
            [Config("a")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var run = Assert.Single(workflow.GetRuns(comparison.Id));
        Assert.Equal(RunOutcome.Finished, run.Outcome);
        var evaluation = Assert.IsType<EvaluationResult>(run.Evaluation);
        Assert.Equal(EvaluationStatus.InfrastructureFailure, evaluation.Status);
        Assert.Equal(Correctness.Unavailable, evaluation.Correctness);
        Assert.Equal([CommandOutcome.NotRun, CommandOutcome.NotRun, CommandOutcome.InvalidReport, CommandOutcome.InvalidReport, CommandOutcome.Passed],
            evaluation.Commands.Select(command => command.Outcome));
        Assert.Equal("runner unavailable", evaluation.Commands[1].Diagnostic);
        Assert.Equal(TestOutcome.Skipped, Assert.Single(evaluation.Commands[4].Tests).Outcome);
    }

    [Fact]
    public async Task UsageDoesNotCountCacheAndReasoningSubsetsOrReplaceMissingCounts()
    {
        var executor = new Executor((request, _) => Task.FromResult(request.Configuration.Id switch
        {
            "complete" => new ExecutionResult(RunOutcome.Finished, new(20, 5, 8, 0, 3)),
            "partial" => new ExecutionResult(RunOutcome.TimedOut, new(InputTokens: 0, IsPartial: true)),
            _ => new ExecutionResult(RunOutcome.Error)
        }));
        using var workflow = new ComparisonWorkflow(_history, executor, NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("complete"), Config("partial"), Config("missing")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var runs = workflow.GetRuns(comparison.Id);
        var usage = Assert.IsType<ReportedUsage>(runs[0].Usage);
        Assert.Equal(25, usage.TotalTokens);
        Assert.Equal(8, usage.CacheReadTokens);
        Assert.Equal(0, usage.CacheWriteTokens);
        Assert.Equal(3, usage.ReasoningTokens);
        Assert.Equal(UsageCompleteness.Complete, usage.Completeness);
        Assert.Equal(RunOutcome.TimedOut, runs[1].Outcome);
        var partial = Assert.IsType<ReportedUsage>(runs[1].Usage);
        Assert.Equal(0, partial.InputTokens);
        Assert.Null(partial.OutputTokens);
        Assert.Null(partial.TotalTokens);
        Assert.Equal(UsageCompleteness.Partial, partial.Completeness);
        Assert.Null(runs[2].Usage);
    }

    [Fact]
    public async Task SkippedJUnitCaseIsNeitherInfrastructureFailureNorPassingCorrectness()
    {
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: new(""))),
            Evaluate(request => [new("tests", 0, request.Task.Id == "skips"
                ? """<testsuite><testcase name="example"><skipped/></testcase></testsuite>"""
                : """<testsuite><testcase name="example"/></testsuite>""")]));
        var check = new AcceptanceCheck("tests", "test");
        var comparison = workflow.CreateComparison([NewTask("passes", check), NewTask("skips", check)], [Config("a")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(Correctness.Passed, runs[0].Evaluation?.Correctness);
        Assert.Equal(EvaluationStatus.Completed, runs[1].Evaluation?.Status);
        Assert.Equal(Correctness.Unavailable, runs[1].Evaluation?.Correctness);
    }

    [Fact]
    public async Task PreparedTaskRetainsItsWithheldCheckInEvaluation()
    {
        using var workflow = new ComparisonWorkflow(_history,
            Returns(new(RunOutcome.Finished, Artifacts: new(""), Cleanup: CleanupStatus.Verified,
                CandidateIdentity: "candidate", CandidateArchive: new byte[] { 1 })),
            Evaluate(_ => [new("acceptance", 0)]),
            new Preflight(Prepare));
        var draft = Draft;
        var comparison = await workflow.PrepareComparisonAsync(draft with
        {
            Task = draft.Task with { WithholdCheck = true }
        });

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var evaluation = Assert.IsType<EvaluationResult>(Assert.Single(workflow.GetRuns(comparison.Id)).Evaluation);
        Assert.True(Assert.Single(evaluation.Commands).Withheld);
        Assert.Contains("Evaluation: Completed", evaluation.DescribeChecks());
        Assert.Contains("acceptance (withheld): Passed", evaluation.DescribeChecks());
    }

    [Fact]
    public async Task RetainedEvaluationSeparatesCheckEvidenceFromUnavailableResults()
    {
        var checks = new AcceptanceCheck[]
        {
            new("build", "build"), new("tests", "test", Withheld: true),
            new("missing", "test"), new("bad-report", "test")
        };
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: new(""))),
            Evaluate(_ => [new("build", 0), new("tests", 1, """
                <testsuite><testcase name="passes" classname="Suite"/><testcase name="fails"><failure message="process exited nonzero"/></testcase>
                <testcase name="errors"><error>fixture did not start</error></testcase>
                <testcase name="skips"><skipped/></testcase></testsuite>
                """), new("bad-report", 0, "<not-junit/>"), new("undeclared", 0)])))
        {
            var comparison = workflow.CreateComparison([NewTask("t", checks)], [Config("a")], repetitions: 1);
            id = comparison.Id;
            await workflow.ExecuteAsync(id, comparison.PlannedRunCount);
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var result = Assert.IsType<EvaluationResult>(Assert.Single(reopened.GetRuns(id)).Evaluation);
        string text = result.DescribeChecks();
        Assert.Contains("Evaluation: Infrastructure failure", text);
        Assert.Contains("Correctness: Failed", text);
        Assert.Contains("evidence, not proof", text);
        Assert.Contains("build: Passed", text);
        Assert.Contains("tests (withheld): Failed", text);
        Assert.Contains("Suite.passes: Passed", text);
        Assert.Contains("fails: Failed - process exited nonzero", text);
        Assert.Contains("errors: Failed - fixture did not start", text);
        Assert.Contains("skips: Skipped", text);
        Assert.Contains("missing: Could not execute", text);
        Assert.Contains("bad-report: Invalid report", text);
        Assert.Contains("undeclared check", text);
    }

    [Fact]
    public async Task MisnestedJUnitSuiteCannotSupplyPassingEvidence()
    {
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: new(""))),
            Evaluate(_ => [new("tests", 0,
                """<testsuites><system-out><testsuite><testcase name="not a reported case"/></testsuite></system-out></testsuites>""")]));
        var comparison = workflow.CreateComparison([NewTask("t", new AcceptanceCheck("tests", "test"))],
            [Config("a")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var evaluation = Assert.IsType<EvaluationResult>(Assert.Single(workflow.GetRuns(comparison.Id)).Evaluation);
        Assert.Equal(Correctness.Unavailable, evaluation.Correctness);
        Assert.Equal(CommandOutcome.InvalidReport, Assert.Single(evaluation.Commands).Outcome);
    }

    [Fact]
    public async Task DeeplyNestedJUnitSuitesPreserveIndividualCases()
    {
        string report = "<testsuites>" + string.Concat(Enumerable.Repeat("<testsuite>", 2048))
            + string.Concat(Enumerable.Repeat("<testcase name='nested'/>", 1000))
            + string.Concat(Enumerable.Repeat("</testsuite>", 2048)) + "</testsuites>";
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: new(""))),
            Evaluate(_ => [new("tests", 0, report)]));
        var comparison = workflow.CreateComparison([NewTask("t", new AcceptanceCheck("tests", "test"))],
            [Config("a")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var evaluation = Assert.IsType<EvaluationResult>(Assert.Single(workflow.GetRuns(comparison.Id)).Evaluation);
        Assert.Equal(Correctness.Passed, evaluation.Correctness);
        Assert.Equal(1000, Assert.Single(evaluation.Commands).Tests.Length);
    }

    [Theory]
    [InlineData("<testsuite>", false)]
    [InlineData("<!DOCTYPE testsuite [<!ENTITY name 'fake'>]><testsuite><testcase name='&name;'/></testsuite>", false)]
    [InlineData("<testsuite/>", false)]
    [InlineData("<testsuite><testcase name='x'><failure/><skipped/></testcase></testsuite>", false)]
    [InlineData("<testsuites><testcase name='x'/></testsuites>", false)]
    [InlineData("<testsuite><testsuites><testsuite><testcase name='x'/></testsuite></testsuites></testsuite>", false)]
    [InlineData("<testsuite><testcase/></testsuite>", false)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    public async Task JUnitRejectsMalformedOrOverLimitReportsWithoutChangingAgentOutcome(string? report, bool withinLimit)
    {
        const string start = "<testsuites><testsuite><testcase name='bounded'/><system-out>";
        const string end = "</system-out></testsuite></testsuites>";
        report ??= start + new string('x', 4 * 1024 * 1024 - start.Length - end.Length + (withinLimit ? 0 : 1)) + end;
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: new(""))),
            Evaluate(_ => [new("tests", 0, report)]));
        var comparison = workflow.CreateComparison([NewTask("t", new AcceptanceCheck("tests", "test"))],
            [Config("a")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var run = Assert.Single(workflow.GetRuns(comparison.Id));
        Assert.Equal(RunOutcome.Finished, run.Outcome);
        var evaluation = Assert.IsType<EvaluationResult>(run.Evaluation);
        var command = Assert.Single(evaluation.Commands);
        if (withinLimit)
        {
            Assert.Equal(EvaluationStatus.Completed, evaluation.Status);
            Assert.Equal("bounded", Assert.Single(command.Tests).Name);
        }
        else
        {
            Assert.Equal(EvaluationStatus.InfrastructureFailure, evaluation.Status);
            Assert.Equal(CommandOutcome.InvalidReport, command.Outcome);
            Assert.Empty(command.Tests);
            Assert.NotNull(command.Diagnostic);
        }
    }

    [Fact]
    public async Task JUnitSuiteFailureWithoutFailedCasesCannotReportPassingCorrectness()
    {
        using var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished, Artifacts: new(""))),
            Evaluate(request => [new("tests", 0, request.Task.Id == "suite-error"
                ? """<testsuite tests="1" errors="1"><testcase name="example"/></testsuite>"""
                : """<testsuites failures="1"><testsuite tests="1"><testcase name="example"/></testsuite></testsuites>""")]));
        var check = new AcceptanceCheck("tests", "test");
        var comparison = workflow.CreateComparison([NewTask("suite-error", check), NewTask("aggregate-failure", check)],
            [Config("a")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        Assert.All(workflow.GetRuns(comparison.Id), run =>
        {
            Assert.Equal(RunOutcome.Finished, run.Outcome);
            var evaluation = Assert.IsType<EvaluationResult>(run.Evaluation);
            Assert.Equal(EvaluationStatus.InfrastructureFailure, evaluation.Status);
            Assert.Equal(Correctness.Unavailable, evaluation.Correctness);
            var command = Assert.Single(evaluation.Commands);
            Assert.Equal(CommandOutcome.InvalidReport, command.Outcome);
            Assert.Equal(TestOutcome.Passed, Assert.Single(command.Tests).Outcome);
        });
    }

    [Fact]
    public async Task CancellationRetainsPartialEvidenceAndStopsFurtherDispatch()
    {
        using var cancellation = new CancellationTokenSource();
        var executor = new Executor((_, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(new ExecutionResult(RunOutcome.Cancelled,
                new(OutputTokens: 3, IsPartial: true), new(Transcript: "partial response")));
        });
        using var workflow = new ComparisonWorkflow(_history, executor, NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a"), Config("b")]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount, cancellation.Token));

        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(comparison.PlannedRunCount, runs.Length);
        var run = runs[0];
        Assert.Equal(RunOutcome.Cancelled, run.Outcome);
        Assert.Equal(UsageCompleteness.Partial, run.Usage?.Completeness);
        Assert.Equal("partial response", workflow.GetArtifacts(run.Id).Transcript);
        Assert.Equal((RunOutcome.Cancelled, (RunOutcome?)null, "b", 1), (runs[1].Outcome, runs[1].AgentOutcome, runs[1].ConfigurationId, runs[1].Sequence));
        Assert.All(runs.Skip(1), notStarted => Assert.Equal((RunOutcome.Cancelled, "Not started: the Comparison was cancelled."),
            (notStarted.Outcome, notStarted.Diagnostic)));
        Assert.Equal(Enumerable.Range(0, runs.Length), runs.Select(recorded => recorded.Sequence));
        Assert.Equal(UsageCompleteness.Unavailable, runs[1].Models?.Completeness);
    }

    [Fact]
    public async Task ModelAttributionIsCompleteOnlyWhenItCoversEveryReportedTotalAndModel()
    {
        var results = new Queue<ExecutionResult>(
        [
            new(RunOutcome.Finished, new(30, 4, Attribution: [new("m", InputTokens: 20, OutputTokens: 4)])),
            new(RunOutcome.Finished, new(30, 4, Attribution: [new("m", InputTokens: 30, OutputTokens: 4)]), ReportedModels: ["m", "router"]),
            new(RunOutcome.Finished, ReportedModels: ["m"]),
            new(RunOutcome.Finished, new(30, 4, Attribution: [new("m", InputTokens: 30, OutputTokens: 4)]), ReportedModels: ["m"])
        ]);
        using var workflow = new ComparisonWorkflow(_history, new Executor((_, _) => Task.FromResult(results.Dequeue())), NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a")], repetitions: 4);

        await workflow.ExecuteAsync(comparison.Id, 4);

        Assert.Equal(
            [(UsageCompleteness.Partial, "m"), (UsageCompleteness.Partial, "m,router"), (UsageCompleteness.Partial, "m"), (UsageCompleteness.Complete, "m")],
            workflow.GetRuns(comparison.Id).Select(run => (run.Models!.Completeness, string.Join(",", run.Models.ModelIds))));
    }

    [Fact]
    public async Task InvalidTokenCountsDoNotInterruptRunsOrPolluteRetainedUsage()
    {
        var results = new Queue<ExecutionResult>(
        [
            new(RunOutcome.Finished, new(long.MaxValue, 1, CacheReadTokens: -1)),
            new(RunOutcome.Error, new(-1, 0, Attribution: [new("m", OutputTokens: 0, ReasoningTokens: -1)])),
            new(RunOutcome.Finished, new(3, 0, Attribution:
                [new("m", InputTokens: long.MaxValue, OutputTokens: 0), new("n", InputTokens: 1, OutputTokens: 0)])),
            new(RunOutcome.Finished, new(long.MaxValue, 0))
        ]);
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, new Executor((_, _) => Task.FromResult(results.Dequeue())), NoEvaluation))
        {
            var comparison = workflow.CreateComparison([NewTask("t")], [Config("a")], repetitions: 4);
            id = comparison.Id;
            await workflow.ExecuteAsync(id, 4);
        }

        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var runs = restarted.GetRuns(id);
        Assert.Equal([RunOutcome.Finished, RunOutcome.Error, RunOutcome.Finished, RunOutcome.Finished], runs.Select(run => run.AgentOutcome));
        Assert.Equal(long.MaxValue, runs[0].Usage!.InputTokens);
        Assert.Null(runs[0].Usage!.TotalTokens);
        Assert.Null(runs[0].Usage!.CacheReadTokens);
        Assert.Equal(UsageCompleteness.Partial, runs[0].Usage!.Completeness);
        Assert.Null(runs[1].Usage!.InputTokens);
        Assert.Equal(0L, runs[1].Usage!.OutputTokens);
        Assert.Null(Assert.Single(runs[1].Usage!.Attribution.GetValueOrDefault()).ReasoningTokens);
        Assert.Equal(UsageCompleteness.Partial, runs[1].Usage!.Completeness);
        Assert.Equal(UsageCompleteness.Partial, runs[2].Models!.Completeness);
        Assert.Equal(new[] { "m", "n" }, runs[2].Models!.ModelIds.AsEnumerable());
        Assert.Equal(long.MaxValue, runs[3].Usage!.TotalTokens);
        Assert.Equal(UsageCompleteness.Complete, runs[3].Usage!.Completeness);
    }

    [Fact]
    public async Task CancelledRunKeepsUsageMeasurementsAndIndependentTimingsAfterRestart()
    {
        using var cancellation = new CancellationTokenSource();
        var timing = new RunTiming(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(9));
        var runtimeUsage = new ReportedRuntimeUsage(1.25m, "fake runtime units", isPartial: true);
        UsageAttribution[] attributed =
        [
            new(ModelId: "observed", InputTokens: 10, OutputTokens: 2, CacheReadTokens: 4, ReasoningTokens: 1),
            new(AgentId: "delegate-1", OutputTokens: 0)
        ];
        var executor = new Executor((_, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(new ExecutionResult(RunOutcome.Cancelled,
                new(Attribution: [.. attributed]), Timing: timing, RuntimeUsage: runtimeUsage));
        });
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, executor, NoEvaluation))
        {
            var config = Config("auto") with { Strategy = new(ModelStrategyKind.Auto, null) };
            var comparison = workflow.CreateComparison([NewTask("t")], [config], repetitions: 1);
            id = comparison.Id;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => workflow.ExecuteAsync(id, comparison.PlannedRunCount, cancellation.Token));
        }

        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var run = Assert.Single(restarted.GetRuns(id));
        Assert.Equal(RunOutcome.Cancelled, run.Outcome);
        Assert.Equal(timing, run.Timing);
        Assert.Equal(runtimeUsage, run.RuntimeUsage);
        var usage = Assert.IsType<ReportedUsage>(run.Usage);
        Assert.Equal(UsageCompleteness.Partial, usage.Completeness);
        Assert.Null(usage.TotalTokens);
        Assert.NotNull(usage.Attribution);
        Assert.Equal(attributed, usage.Attribution.Value);
    }

    [Fact]
    public void HistoricalPayloadAndIdentifierOnlyAttributionDoNotInventMeasurements()
    {
        var old = Assert.IsType<Run>(System.Text.Json.JsonSerializer.Deserialize<Run>("""
            {"TaskId":"t","ConfigurationId":"c","Outcome":1,"Usage":{"InputTokens":20,"OutputTokens":5}}
            """));
        Assert.Null(old.Timing);
        Assert.Null(old.RuntimeUsage);
        Assert.Null(old.Usage!.Attribution);
        Assert.Equal(25, old.Usage.TotalTokens);
        var attribution = new ReportedUsage(Attribution: [new(ModelId: "observed")]);
        Assert.Equal(UsageCompleteness.Unavailable, attribution.Completeness);
        Assert.Null(attribution.TotalTokens);
    }

    [Fact]
    public void RuntimeUsageRequiresANamedUnit()
    {
        Assert.Throws<ArgumentException>("unit", () => new ReportedRuntimeUsage(1m, " "));
    }

    [Fact]
    public async Task HumanReviewSurvivesRestartWithoutChangingProtectedResults()
    {
        const string note = "Reviewed manually.\n{\"correctness\":\"not a check\"}";
        RunArtifacts evidence = new("fake patch", "retained transcript");
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history,
            Returns(new(RunOutcome.Finished, Artifacts: evidence)), Evaluate(_ => [new("tests", 1)])))
        {
            var comparison = workflow.CreateComparison([NewTask("t", new AcceptanceCheck("tests", "test"))], [Config("a")], repetitions: 1);
            id = comparison.Id;
            await workflow.ExecuteAsync(id, comparison.PlannedRunCount);
            var run = Assert.Single(workflow.GetRuns(id));
            Assert.Null(run.HumanReview);
            workflow.SetHumanReview(run.Id, "Initial note");
            workflow.SetHumanReview(run.Id, note);
            Assert.Throws<ArgumentException>(() => workflow.SetHumanReview(run.Id, " "));
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var saved = Assert.Single(reopened.GetRuns(id));
        Assert.Equal(note, saved.HumanReview);
        Assert.Equal(RunOutcome.Finished, saved.Outcome);
        Assert.Equal(RunOutcome.Finished, saved.AgentOutcome);
        Assert.Equal(Correctness.Failed, saved.Evaluation?.Correctness);
        Assert.Equal(CommandOutcome.Failed, Assert.Single(saved.Evaluation!.Commands).Outcome);
        Assert.Equal(evidence, reopened.GetArtifacts(saved.Id));

        reopened.SetHumanReview(saved.Id, null);
        Assert.Null(Assert.Single(reopened.GetRuns(id)).HumanReview);
    }

    [Fact]
    public async Task HumanReviewContainingTheConfiguredCredentialIsRefusedWithoutReplacingTheNote()
    {
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, Returns(new(RunOutcome.Finished)), NoEvaluation))
        {
            var comparison = workflow.CreateComparison([NewTask("t")], [Config("a")], repetitions: 1);
            id = comparison.Id;
            await workflow.ExecuteAsync(id, comparison.PlannedRunCount);
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(Prepare, Secret: "fake-token"));
        var run = Assert.Single(reopened.GetRuns(id));
        reopened.SetHumanReview(run.Id, "Existing review");
        var refusal = Assert.Throws<UnsafeDraftException>(() => reopened.SetHumanReview(run.Id, "Do not retain fake-token"));
        Assert.DoesNotContain("fake-token", refusal.Message);
        Assert.Equal("Existing review", Assert.Single(reopened.GetRuns(id)).HumanReview);
    }

    [Fact]
    public async Task HumanReviewCannotChangeAnActiveOrUnknownRun()
    {
        var started = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Executor((request, _) =>
        {
            started.SetResult(request.RunId);
            return finish.Task;
        });
        using var workflow = new ComparisonWorkflow(_history, executor, NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a")], repetitions: 1);
        var running = workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);
        try
        {
            var runId = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Throws<InvalidOperationException>(() => workflow.SetHumanReview(runId, "Too soon"));
            Assert.Throws<InvalidOperationException>(() => workflow.SetHumanReview(Guid.NewGuid(), "Unknown Run"));
        }
        finally
        {
            finish.SetResult(new(RunOutcome.Finished));
            await running;
        }

        Assert.Null(Assert.Single(workflow.GetRuns(comparison.Id)).HumanReview);
    }

    private static Configuration Config(string id) => new(id, new(ModelStrategyKind.Fixed, "fake-model"), ["edit"], [], []);

    private static ComparisonDraft Strategies(params ConfigurationDraft[] configurations) =>
        Draft with { Configurations = [.. configurations] };

    private static ConfigurationDraft Fixed(string name, string model) => new(name, new(ModelStrategyKind.Fixed, model));

    [Fact]
    public async Task SavedConfigurationsRunOnceEachFromTheSameStartingStateWithTheirOwnEvidence()
    {
        using (var setup = new ComparisonWorkflow(_history, NoExecution, NoEvaluation))
        {
            setup.SaveConfiguration(Fixed("Terra", "model-a"));
            var second = setup.SaveConfiguration(Fixed("Other", "model-x"));
            setup.SaveConfiguration(Fixed("Other", "model-b"), second.Id);
            Assert.Throws<ArgumentException>(() => setup.SaveConfiguration(Fixed(" terra ", "model-c")));
            Assert.Throws<ArgumentException>(() => setup.SaveConfiguration(new("No model", new(ModelStrategyKind.Fixed, null))));
            Assert.Throws<ArgumentException>(() => setup.SaveConfiguration(new("Auto", new(ModelStrategyKind.Auto, "model-a"))));
        }
        using (var guarded = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(Prepare, Secret: "secret-token")))
        {
            Assert.Throws<UnsafeDraftException>(() => guarded.SaveConfiguration(Fixed("has secret-token", "model-c")));
            Assert.Throws<UnsafeDraftException>(() => guarded.SaveConfiguration(Fixed("Leaky", "secret-token")));
            await Assert.ThrowsAsync<UnsafeDraftException>(() => guarded.PrepareComparisonAsync(Strategies(Fixed("Leaky", "secret-token"))));
        }

        var requests = new List<ExecutionRequest>();
        int active = 0;
        var executor = new Executor(async (request, _) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            await Task.Yield();
            requests.Add(request);
            Interlocked.Decrement(ref active);
            string model = request.Configuration.Strategy.ModelId!;
            return new(requests.Count == 1 ? RunOutcome.Finished : RunOutcome.TimedOut,
                new(10, 2, Attribution: [new(ModelId: model, InputTokens: 10, OutputTokens: 2)]),
                new($"diff from {model}"), Cleanup: CleanupStatus.Verified, CandidateIdentity: $"candidate-{model}",
                CandidateArchive: "archive"u8.ToArray());
        });
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, executor, Evaluate(request => [new("acceptance", 0)]), new Preflight(Prepare)))
        {
            var saved = workflow.GetSavedConfigurations();
            Assert.Equal([Fixed("Terra", "model-a"), Fixed("Other", "model-b")], saved.Select(configuration => configuration.Draft));
            var comparison = await workflow.PrepareComparisonAsync(Strategies([.. saved.Select(configuration => configuration.Draft)]));
            id = comparison.Id;
            Assert.Equal(2, comparison.PlannedRunCount);
            Assert.Equal(["Terra", "Other"], comparison.Configurations.Select(configuration => configuration.Id));
            Assert.Empty(requests);
            await workflow.ExecuteAsync(id, confirmedRunCount: 2);
        }

        Assert.Equal(["model-a", "model-b"], requests.Select(request => request.Configuration.Strategy.ModelId));
        Assert.Single(requests.Select(request => (request.StartingCommit, request.PreparedEnvironment, request.PreparedState)).Distinct());
        Assert.Equal("prepared-state", requests[0].PreparedState);
        Assert.Equal(2, requests.Select(request => request.RunId).Distinct().Count());
        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var runs = reopened.GetRuns(id);
        Assert.Equal(requests.Select(request => request.RunId), runs.Select(run => run.Id));
        Assert.Equal([RunOutcome.Finished, RunOutcome.TimedOut], runs.Select(run => run.Outcome));
        Assert.Equal([Correctness.Passed, Correctness.Passed], runs.Select(run => run.Evaluation?.Correctness));
        Assert.Equal([new ModelStrategy(ModelStrategyKind.Fixed, "model-a"), new(ModelStrategyKind.Fixed, "model-b")],
            runs.Select(run => run.RequestedStrategy));
        Assert.Equal(["model-a", "model-b"], runs.Select(run => Assert.Single(run.Models!.ModelIds)));
        Assert.All(runs, run => Assert.Equal(UsageCompleteness.Complete, run.Models!.Completeness));
        Assert.Equal(["diff from model-a", "diff from model-b"], runs.Select(run => reopened.GetArtifacts(run.Id).CodePatch));
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("substituted")]
    [InlineData("revoked")]
    public async Task UnavailableOrSubstitutedStrategyNeverStartsARun(string failure)
    {
        StrategyAvailability[] offered =
        [
            new(new(ModelStrategyKind.Fixed, "model-a"), "Model A", true),
            new(new(ModelStrategyKind.Fusion, null), "Fusion", false, "Not verified for protected Runs.")
        ];
        var requested = Strategies(Fixed("A", "model-a"), Fixed("B", "model-b"));
        int dispatches = 0;
        var preflight = new Preflight(draft => failure switch
        {
            "unavailable" => throw new ComparisonBlockedException("Model strategy 'model-b' is not available to this account."),
            "substituted" => Prepare(draft) with
            {
                Configurations = [.. Prepare(draft).Configurations.Select(configuration => configuration.Id == "B"
                    ? configuration with { Strategy = new(ModelStrategyKind.Fixed, "model-a") } : configuration)]
            },
            _ => Prepare(draft)
        }, comparison =>
        {
            if (comparison.Configurations.Any(configuration => configuration.Strategy.ModelId == "model-b"))
            {
                throw new ComparisonBlockedException("Model strategy 'model-b' is no longer available to this account.");
            }
        }, [.. offered]);
        using var workflow = new ComparisonWorkflow(_history, new Executor((_, _) =>
        {
            dispatches++;
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished));
        }), NoEvaluation, preflight);

        Assert.Equal(offered, await workflow.DiscoverStrategiesAsync());
        if (failure == "revoked")
        {
            var comparison = await workflow.PrepareComparisonAsync(requested);
            var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(comparison.Id, 2));
            Assert.Contains("model-b", refusal.Message);
            Assert.Empty(workflow.GetRuns(comparison.Id));
        }
        else
        {
            var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(requested));
            Assert.Contains(failure == "unavailable" ? "model-b" : "substituted", refusal.Message);
            Assert.Empty(workflow.GetComparisons());
            Assert.Equal(PreparationStatus.Blocked, Assert.Single(workflow.GetSavedTasks()).Preparation.Status);
        }
        Assert.Equal(0, dispatches);
    }

    [Fact]
    public async Task AutomaticAndCompositeRoutingKeepUndisclosedModelsUnknown()
    {
        var executor = new Executor((request, _) => Task.FromResult(new ExecutionResult(RunOutcome.Finished,
            request.Configuration.Strategy.Kind == ModelStrategyKind.Auto
                ? new(InputTokens: 30, IsPartial: true, Attribution:
                    [new(ModelId: "routed-model", InputTokens: 20), new(AgentId: "delegate", InputTokens: 10)])
                : new(InputTokens: 15, OutputTokens: 4),
            new("diff"), Cleanup: CleanupStatus.Verified, CandidateIdentity: "candidate", CandidateArchive: "archive"u8.ToArray())));
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, executor, Evaluate(_ => [new("acceptance", 1)]), new Preflight(Prepare)))
        {
            var comparison = await workflow.PrepareComparisonAsync(Strategies(
                new("Auto", new(ModelStrategyKind.Auto, null)), new("Fusion", new(ModelStrategyKind.Fusion, null))));
            id = comparison.Id;
            await workflow.ExecuteAsync(id, 2);
        }

        using var reopened = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var runs = reopened.GetRuns(id);
        Assert.Equal([ModelStrategyKind.Auto, ModelStrategyKind.Fusion], runs.Select(run => run.RequestedStrategy?.Kind));
        Assert.All(runs, run => Assert.Null(run.RequestedStrategy?.ModelId));
        var routed = runs[0].Models!;
        Assert.Equal(["routed-model"], routed.ModelIds.AsEnumerable());
        Assert.Equal(UsageCompleteness.Partial, routed.Completeness);
        var composite = runs[1].Models!;
        Assert.Empty(composite.ModelIds);
        Assert.Equal(UsageCompleteness.Unavailable, composite.Completeness);
        Assert.Equal(UsageCompleteness.Complete, runs[1].Usage?.Completeness);
    }

    [Fact]
    public async Task ConfiguredExecutionLimitReachesTheExecutor()
    {
        TimeSpan? requested = null;
        using var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            requested = request.Timeout;
            return Task.FromResult(new ExecutionResult(RunOutcome.TimedOut, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(
            Draft with { Task = Draft.Task with { Limits = new(TimeSpan.FromMinutes(30)) } });
        Assert.Equal(TimeSpan.FromMinutes(30), Assert.Single(comparison.Tasks).RunTimeout);

        await workflow.ExecuteAsync(comparison.Id, 1);

        Assert.Equal(TimeSpan.FromMinutes(30), requested);
        Assert.Equal(RunOutcome.TimedOut, Assert.Single(workflow.GetRuns(comparison.Id)).Outcome);
    }

    [Fact]
    public async Task TypedEventsArePersistedAsTheyArriveAndRemainAfterAnInterruptedRun()
    {
        Guid comparisonId;
        var live = new List<RunEvent>();
        using (var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            request.Events!.Report(new(RunEventKind.Stage, "ExecutorSetup"));
            request.Events.Report(new(RunEventKind.ToolStarted, "bash"));
            request.Events.Report(new(RunEventKind.ToolCompleted, "free text is not an identifier"));
            request.Events.Report(new(RunEventKind.Session, "token-secret-value"));
            request.Events.Report(new(RunEventKind.Ended, "Finished"));
            throw new IOException("Simulate a host failure during the Run.");
        }), NoEvaluation, new Preflight(Prepare, Secret: "secret")))
        {
            var comparison = await workflow.PrepareComparisonAsync(Draft);
            comparisonId = comparison.Id;
            await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(comparisonId, 1, progress: new Collect(live)));
        }

        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var run = Assert.Single(restarted.GetRuns(comparisonId));
        Assert.Equal(RunOutcome.Interrupted, run.Outcome);
        var events = restarted.GetEvents(run.Id);
        Assert.Equal(
            [(RunEventKind.Started, null), (RunEventKind.Stage, "ExecutorSetup"), (RunEventKind.ToolStarted, "bash"),
             (RunEventKind.ToolCompleted, null), (RunEventKind.Session, null), (RunEventKind.Ended, "Interrupted")],
            events.Select(item => (item.Kind, item.Name)));
        Assert.All(events, item => Assert.Equal((run.Id, 0), (item.RunId, item.Sequence)));
        Assert.Equal(events, live);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingTheActiveRunContinuesOnlyAfterVerifiedCleanup(bool reportsVerifiedCleanup)
    {
        ComparisonWorkflow? owner = null;
        int dispatches = 0;
        using var workflow = owner = new ComparisonWorkflow(_history, new Executor(async (_, token) =>
        {
            if (++dispatches > 1)
            {
                return new(RunOutcome.Error, Cleanup: CleanupStatus.Verified);
            }
            Assert.True(owner!.CancelCurrentRun());
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
            Assert.True(token.IsCancellationRequested);
            // A verified adapter reports its cleanup with the cancelled outcome; otherwise cleanup stays unknown.
            return reportsVerifiedCleanup ? new(RunOutcome.Cancelled, Cleanup: CleanupStatus.Verified)
                : throw new OperationCanceledException(token);
        }), NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(Fixed("A", "model-a"), Fixed("B", "model-b")));

        await workflow.ExecuteAsync(comparison.Id, 2);

        Assert.False(workflow.CancelCurrentRun());
        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(RunOutcome.Cancelled, runs[0].Outcome);
        Assert.Equal(reportsVerifiedCleanup ? CleanupStatus.Verified : CleanupStatus.Unverified, runs[0].Cleanup);
        Assert.Equal(reportsVerifiedCleanup ? 2 : 1, dispatches);
        Assert.Equal(RunOutcome.Error, runs[1].Outcome);
        Assert.Equal(reportsVerifiedCleanup ? RunOutcome.Error : null, runs[1].AgentOutcome);
        if (!reportsVerifiedCleanup)
        {
            Assert.Contains("cleanup was not verified", runs[1].Diagnostic);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingDuringEvaluationKeepsTheVerifiedCleanupOnlyWhenEvaluationReleased(bool released)
    {
        ComparisonWorkflow? owner = null;
        int dispatches = 0;
        using var workflow = owner = new ComparisonWorkflow(_history, new Executor((_, _) =>
        {
            dispatches++;
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished, Artifacts: new("diff"), Cleanup: CleanupStatus.Verified,
                CandidateIdentity: "candidate", CandidateArchive: "archive"u8.ToArray()));
        }), Evaluate(_ =>
        {
            Assert.True(owner!.CancelCurrentRun());
            return released ? throw new OperationCanceledException()
                : throw new RunInfrastructureException("Evaluation release was not verified.", CleanupStatus.Unverified);
        }), new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(Fixed("A", "model-a"), Fixed("B", "model-b")));

        await workflow.ExecuteAsync(comparison.Id, 2);

        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(RunOutcome.Cancelled, runs[0].Outcome);
        Assert.Equal(released ? CleanupStatus.Verified : CleanupStatus.Unverified, runs[0].Cleanup);
        Assert.Equal(released ? 2 : 1, dispatches);
        Assert.Equal(RunEventKind.Evaluating, workflow.GetEvents(runs[0].Id)[^2].Kind);
        Assert.NotNull(runs[0].Timing?.EvaluationElapsed);
    }

    [Fact]
    public async Task CancelledRunWithUnknownCleanupStopsLaterRunsWithoutPreflight()
    {
        ComparisonWorkflow? owner = null;
        int dispatches = 0;
        using var workflow = owner = new ComparisonWorkflow(_history, new Executor((_, token) =>
        {
            dispatches++;
            Assert.True(owner!.CancelCurrentRun());
            throw new OperationCanceledException(token);
        }), NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a"), Config("b")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, 2);

        Assert.Equal(1, dispatches);
        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal((RunOutcome.Cancelled, CleanupStatus.Unverified), (runs[0].Outcome, runs[0].Cleanup));
        Assert.Contains("Not started", runs[1].Diagnostic);
    }

    [Fact]
    public async Task FailingProgressObserverCannotInterruptRuns()
    {
        int dispatches = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            dispatches++;
            request.Events!.Report(new(RunEventKind.Stage, "Release"));
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(Fixed("A", "model-a"), Fixed("B", "model-b")));

        await workflow.ExecuteAsync(comparison.Id, 2, progress: new Throwing());

        Assert.Equal(2, dispatches);
        Assert.All(workflow.GetRuns(comparison.Id), run => Assert.Equal(CleanupStatus.Verified, run.Cleanup));
        Assert.Contains(workflow.GetEvents(workflow.GetRuns(comparison.Id)[0].Id), item => item.Name == "Release");
    }

    [Fact]
    public async Task EventsBeyondTheCapAreDroppedButTheEndIsStillSaved()
    {
        using var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            for (int i = 0; i < 5005; i++)
            {
                request.Events!.Report(new(RunEventKind.ToolStarted, "bash"));
            }
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Draft);

        await workflow.ExecuteAsync(comparison.Id, 1);

        var run = Assert.Single(workflow.GetRuns(comparison.Id));
        var events = workflow.GetEvents(run.Id);
        Assert.Equal(5001, events.Length);
        Assert.Equal((RunEventKind.Ended, "Error"), (events[^1].Kind, events[^1].Name));
        Assert.Contains("Some execution events could not be saved.", run.Diagnostic);
    }

    [Fact]
    public async Task EventsThatCannotBeSavedAreReportedOnTheRun()
    {
        using var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            string events = Path.Combine(_history, "artifacts", request.RunId.ToString("N"), "events.jsonl");
            File.Delete(events);
            Directory.CreateDirectory(events);
            request.Events!.Report(new(RunEventKind.ToolStarted, "bash"));
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Draft);

        await workflow.ExecuteAsync(comparison.Id, 1);

        var run = Assert.Single(workflow.GetRuns(comparison.Id));
        Assert.Equal(RunOutcome.Error, run.Outcome);
        Assert.Contains("Some execution events could not be saved.", run.Diagnostic);
    }

    [Fact]
    public async Task RerunPreparesAFreshComparisonThatStillNeedsApproval()
    {
        var requests = new List<ExecutionRequest>();
        Guid original;
        using (var first = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            requests.Add(request);
            throw new IOException("Simulate a host failure during the Run.");
        }), NoEvaluation, new Preflight(Prepare)))
        {
            original = (await first.PrepareComparisonAsync(Draft)).Id;
            await Assert.ThrowsAsync<IOException>(() => first.ExecuteAsync(original, 1));
        }

        using var restarted = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(Prepare));
        var interrupted = Assert.Single(restarted.GetRuns(original));
        Assert.Equal(RunOutcome.Interrupted, interrupted.Outcome);

        var rerun = await restarted.PrepareRerunAsync(original);
        Assert.NotEqual(original, rerun.Id);
        Assert.Equal(restarted.GetComparison(original).Configurations.Select(item => (item.Id, item.Strategy)),
            rerun.Configurations.Select(item => (item.Id, item.Strategy)));
        Assert.Single(requests);
        restarted.DiscardReview();
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => restarted.ExecuteAsync(rerun.Id, 1));
        Assert.Single(requests);

        rerun = await restarted.PrepareRerunAsync(original);
        await restarted.ExecuteAsync(rerun.Id, 1);

        Assert.Equal(2, requests.Count);
        Assert.NotEqual(interrupted.Id, requests[1].RunId);
        Assert.Equal((requests[0].StartingCommit, requests[0].PreparedState, requests[0].Prompt, requests[0].Timeout),
            (requests[1].StartingCommit, requests[1].PreparedState, requests[1].Prompt, requests[1].Timeout));
        Assert.Equal(RunOutcome.Interrupted, Assert.Single(restarted.GetRuns(original)).Outcome);
        Assert.Equal(RunOutcome.Error, Assert.Single(restarted.GetRuns(rerun.Id)).Outcome);
    }

    [Fact]
    public async Task RefusedRerunWithdrawsThePendingReview()
    {
        int dispatches = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor((_, _) =>
        {
            dispatches++;
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(Prepare));
        var pending = await workflow.PrepareComparisonAsync(Draft);

        await Assert.ThrowsAnyAsync<Exception>(() => workflow.PrepareRerunAsync(Guid.NewGuid()));

        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(pending.Id, 1));
        Assert.Equal(0, dispatches);
    }

    [Fact]
    public async Task UnpreparedComparisonCannotBeRerun()
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a")], repetitions: 1);

        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareRerunAsync(comparison.Id));
    }
    [Fact]
    public async Task UnverifiedCleanupStopsLaterRunsFromStarting()
    {
        int dispatches = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor((_, _) =>
        {
            dispatches++;
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Unverified,
                Diagnostic: "Role release was not verified."));
        }), NoEvaluation, new Preflight(Prepare));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(Fixed("A", "model-a"), Fixed("B", "model-b")));
        await workflow.ExecuteAsync(comparison.Id, 2);

        Assert.Equal(1, dispatches);
        var runs = workflow.GetRuns(comparison.Id);
        Assert.Equal(("Role release was not verified.", CleanupStatus.Unverified), (runs[0].Diagnostic, runs[0].Cleanup));
        Assert.Equal((RunOutcome.Error, (RunOutcome?)null, "B"), (runs[1].Outcome, runs[1].AgentOutcome, runs[1].ConfigurationId));
        Assert.Contains("Not started", runs[1].Diagnostic);
    }

    [Fact]
    public async Task ExplicitUnverifiedCleanupStopsLaterRunsWithoutPreflight()
    {
        int dispatches = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor((_, _) =>
        {
            dispatches++;
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished, Cleanup: CleanupStatus.Unverified));
        }), NoEvaluation);
        var comparison = workflow.CreateComparison([NewTask("t")], [Config("a"), Config("b")], repetitions: 1);

        await workflow.ExecuteAsync(comparison.Id, 2);

        Assert.Equal(1, dispatches);
        Assert.Contains("Not started", workflow.GetRuns(comparison.Id)[1].Diagnostic);
    }

    [Fact]
    public async Task RefusedReplacementWithdrawsThePreviousApproval()
    {
        int dispatches = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor((_, _) =>
        {
            dispatches++;
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished));
        }), NoEvaluation, new Preflight(Prepare));
        var approved = await workflow.PrepareComparisonAsync(Strategies(Fixed("A", "model-a")));

        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(Strategies(Fixed("A", "model-a"), Fixed(" a ", "model-b"))));
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.ExecuteAsync(approved.Id, approved.PlannedRunCount));

        Assert.Equal(0, dispatches);
    }

    private static ConfigurationDraft ReadOnly(string name = "Read only") =>
        new(name, new(ModelStrategyKind.Fixed, "model-r"), ["view", "edit"], ["edit"], "high");

    [Fact]
    public async Task ToolAndReasoningSettingsSurviveSavingPreparationRestartAndRerun()
    {
        var drafts = new List<ComparisonDraft>();
        var requests = new List<ExecutionRequest>();
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(draft => { drafts.Add(draft); return KeepSettings(draft); })))
        {
            workflow.SaveConfiguration(ReadOnly());
            workflow.SaveConfiguration(Fixed("Defaults", "model-d"));
            var comparison = await workflow.PrepareComparisonAsync(
                Strategies([.. workflow.GetSavedConfigurations().Select(saved => saved.Draft)]));
            id = comparison.Id;
            await workflow.ExecuteAsync(id, comparison.PlannedRunCount);
        }

        var sent = requests.Single(request => request.Configuration.Id == "Read only").Configuration;
        Assert.Equal("edit,view|edit|high", Settings(sent.Tools, sent.DeniedTools, sent.ReasoningEffort));
        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(draft => { drafts.Add(draft); return KeepSettings(draft); }));
        var saved = restarted.GetSavedConfigurations();
        Assert.Equal("view,edit|edit|high",
            Settings(saved[0].Draft.AvailableTools, saved[0].Draft.DeniedTools, saved[0].Draft.ReasoningEffort));
        // A draft saved without settings keeps the runtime defaults rather than gaining an empty tool list.
        Assert.True(saved[1].Draft.AvailableTools.IsDefault && saved[1].Draft.DeniedTools.IsDefault);
        Assert.Null(saved[1].Draft.ReasoningEffort);
        var persisted = restarted.GetComparison(id).Configurations[0];
        Assert.Equal("edit,view|edit|high", Settings(persisted.Tools, persisted.DeniedTools, persisted.ReasoningEffort));

        await restarted.PrepareRerunAsync(id);
        var rerun = drafts[^1].Configurations[0];
        Assert.Equal("edit,view|edit|high", Settings(rerun.AvailableTools, rerun.DeniedTools, rerun.ReasoningEffort));

        static string Settings(ImmutableArray<string> tools, ImmutableArray<string> denied, string? effort) =>
            $"{string.Join(",", tools)}|{string.Join(",", denied)}|{effort}";
    }

    [Theory]
    [InlineData("tools")]
    [InlineData("denied")]
    [InlineData("reasoning")]
    public async Task PreflightThatChangesToolOrReasoningSettingsCannotCreateARun(string changed)
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft =>
        {
            var prepared = KeepSettings(draft);
            var configuration = prepared.Configurations[0];
            return prepared with
            {
                Configurations = [changed switch
                {
                    "tools" => configuration with { Tools = ["bash", "edit", "view"] },
                    "denied" => configuration with { DeniedTools = [] },
                    _ => configuration with { ReasoningEffort = null }
                }]
            };
        }));

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(Strategies(ReadOnly())));
        Assert.Contains("not substituted", refusal.Message);
        Assert.Empty(workflow.GetComparisons());
    }

    [Fact]
    public async Task MalformedToolAndReasoningSettingsAreRefusedBeforeSavingOrPreflight()
    {
        int preflights = 0;
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(draft => { preflights++; return KeepSettings(draft); }, Secret: "secret-token"));
        var tooMany = Enumerable.Range(0, ComparisonWorkflow.MaxConfigurationTools + 1).Select(index => $"tool{index}").ToArray();
        foreach (var malformed in new[]
        {
            ReadOnly() with { AvailableTools = [""] },
            ReadOnly() with { AvailableTools = ["view tool"] },
            ReadOnly() with { AvailableTools = [new string('v', 65)] },
            ReadOnly() with { AvailableTools = [.. tooMany] },
            ReadOnly() with { DeniedTools = [.. tooMany] },
            ReadOnly() with { DeniedTools = ["\n"] },
            ReadOnly() with { ReasoningEffort = "" },
            ReadOnly() with { ReasoningEffort = "very high" },
            ReadOnly() with { ReasoningEffort = new string('h', 33) }
        })
        {
            Assert.Throws<ArgumentException>(() => workflow.SaveConfiguration(malformed));
            await Assert.ThrowsAsync<ArgumentException>(() => workflow.PrepareComparisonAsync(Strategies(malformed)));
        }
        Assert.Throws<UnsafeDraftException>(() => workflow.SaveConfiguration(ReadOnly() with { AvailableTools = ["secret-token"] }));
        Assert.Throws<UnsafeDraftException>(() => workflow.SaveConfiguration(ReadOnly() with { DeniedTools = ["secret-token"] }));
        Assert.Throws<UnsafeDraftException>(() => workflow.SaveConfiguration(ReadOnly() with { ReasoningEffort = "secret-token" }));
        Assert.Empty(workflow.GetSavedConfigurations());
        Assert.Equal(0, preflights);
        // At the maximum size, an explicit list (including an empty one) is accepted for the runtime to verify.
        workflow.SaveConfiguration(ReadOnly() with { AvailableTools = [.. tooMany[1..]], DeniedTools = [] });
        workflow.SaveConfiguration(ReadOnly("No tools") with { AvailableTools = [], DeniedTools = [] });
    }

    [Fact]
    public async Task NoEditConfigurationWarnsBeforeLaunchAndEvaluatesTheUnchangedProject()
    {
        var evaluated = new List<EvaluationRequest>();
        using var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            bool canEdit = request.Configuration.CanEdit;
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished,
                Artifacts: new(canEdit ? "diff --git a/sample.py b/sample.py" : "",
                    canEdit ? null : "Apply this patch yourself:\ndiff --git a/sample.py b/sample.py"),
                Cleanup: CleanupStatus.Verified, CandidateIdentity: canEdit ? "edited" : "pinned-baseline",
                CandidateArchive: "archive"u8.ToArray()));
        }), Evaluate(request =>
        {
            evaluated.Add(request);
            return [new("acceptance", 1)];
        }), new Preflight(KeepSettings));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(Fixed("Editor", "model-e"), ReadOnly(),
            ReadOnly("No tools") with { AvailableTools = [], DeniedTools = [] }));

        Assert.Equal(["Read only", "No tools"], comparison.LaunchWarnings.Select(warning => warning.ConfigurationId));
        Assert.All(comparison.LaunchWarnings, warning => Assert.Contains("unchanged project", warning.Message));
        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        var runs = workflow.GetRuns(comparison.Id);
        Assert.All(runs, run => Assert.Equal((RunOutcome.Finished, Correctness.Failed), (run.Outcome, run.Evaluation?.Correctness)));
        Assert.Equal(["diff --git a/sample.py b/sample.py", "", ""], evaluated.Select(request => request.CodePatch));
        Assert.Equal(["edited", "pinned-baseline", "pinned-baseline"], evaluated.Select(request => request.CandidateIdentity));
        var readOnly = runs.Single(run => run.ConfigurationId == "Read only");
        Assert.Equal(new RunArtifacts("", "Apply this patch yourself:\ndiff --git a/sample.py b/sample.py"),
            workflow.GetArtifacts(readOnly.Id));
        Assert.Equal("pinned-baseline", readOnly.CandidateIdentity);
    }

    [Fact]
    public async Task PermissionDenialsArePersistedAsRunEvents()
    {
        using var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            request.Events!.Report(new(RunEventKind.PermissionDenied, "edit"));
            request.Events.Report(new(RunEventKind.PermissionDenied, "not an identifier"));
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(KeepSettings));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(ReadOnly()));
        await workflow.ExecuteAsync(comparison.Id, 1);

        var events = workflow.GetEvents(Assert.Single(workflow.GetRuns(comparison.Id)).Id);
        Assert.Equal([(RunEventKind.PermissionDenied, "edit"), (RunEventKind.PermissionDenied, null)],
            events.Where(item => item.Kind == RunEventKind.PermissionDenied).Select(item => (item.Kind, item.Name)));
    }

    private static McpServerSettings Notes => new("notes", ["python3", "tools/notes.py"], ["read_note"]);

    [Fact]
    public async Task NetworkWebAndMcpSettingsAreOffByDefaultAndSurviveSavingPreparationRestartAndRerun()
    {
        string defaults = System.Text.Json.JsonSerializer.Serialize(Fixed("Defaults", "model-d"));
        Assert.DoesNotContain("TaskNetwork", defaults);
        Assert.DoesNotContain("WebTools", defaults);
        Assert.DoesNotContain("McpServers", defaults);
        Assert.Equal((TaskNetworkMode.Blocked, false, true),
            (Fixed("x", "m").TaskNetwork, Fixed("x", "m").WebTools, Fixed("x", "m").McpServers.IsDefault));

        var drafts = new List<ComparisonDraft>();
        var requests = new List<ExecutionRequest>();
        var withMcp = Fixed("With MCP", "model-m") with { McpServers = [Notes] };
        Guid id;
        using (var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(new ExecutionResult(RunOutcome.Error, Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(draft => { drafts.Add(draft); return KeepSettings(draft, contract: "admitted"); })))
        {
            workflow.SaveConfiguration(withMcp);
            var comparison = await workflow.PrepareComparisonAsync(Strategies(withMcp));
            id = comparison.Id;
            await workflow.ExecuteAsync(id, comparison.PlannedRunCount);
        }

        var sent = Assert.Single(requests).Configuration;
        Assert.Equal("notes|python3 tools/notes.py|read_note|admitted", Mcp(Assert.Single(sent.McpServers)));
        Assert.Equal((TaskNetworkMode.Blocked, false), (sent.TaskNetwork, sent.WebTools));
        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(draft => { drafts.Add(draft); return KeepSettings(draft); }));
        Assert.Equal("notes|python3 tools/notes.py|read_note|", Mcp(Assert.Single(Assert.Single(restarted.GetSavedConfigurations()).Draft.McpServers)));
        Assert.Equal("notes|python3 tools/notes.py|read_note|admitted",
            Mcp(Assert.Single(restarted.GetComparison(id).Configurations[0].McpServers)));

        await restarted.PrepareRerunAsync(id);
        // A rerun asks the runtime to admit the server again rather than trusting the earlier contract.
        Assert.Equal("notes|python3 tools/notes.py|read_note|", Mcp(Assert.Single(drafts[^1].Configurations[0].McpServers)));

        static string Mcp(McpServerSettings server) =>
            $"{server.Name}|{string.Join(" ", server.Command)}|{string.Join(",", server.AllowedTools)}|{server.Contract}";
    }

    [Theory]
    [InlineData("network")]
    [InlineData("web")]
    [InlineData("mcp-dropped")]
    [InlineData("mcp-command")]
    [InlineData("mcp-tools")]
    public async Task PreflightThatChangesNetworkWebOrMcpSettingsCannotCreateARun(string changed)
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft =>
        {
            var prepared = KeepSettings(draft);
            var configuration = prepared.Configurations[0];
            return prepared with
            {
                Configurations = [changed switch
                {
                    "network" => configuration with { TaskNetwork = TaskNetworkMode.Unrestricted },
                    "web" => configuration with { WebTools = true },
                    "mcp-dropped" => configuration with { McpServers = [] },
                    "mcp-command" => configuration with { McpServers = [Notes with { Command = ["python3", "other.py"] }] },
                    _ => configuration with { McpServers = [Notes with { AllowedTools = ["read_note", "write_note"] }] }
                }]
            };
        }));

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
            workflow.PrepareComparisonAsync(Strategies(ReadOnly() with { McpServers = [Notes] })));
        Assert.Contains("not substituted", refusal.Message);
        Assert.Empty(workflow.GetComparisons());
    }

    [Fact]
    public async Task MalformedNetworkAndMcpSettingsAreRefusedBeforeSavingOrPreflight()
    {
        int preflights = 0;
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(draft => { preflights++; return KeepSettings(draft); }, Secret: "secret-token"));
        McpServerSettings Server(string name) => Notes with { Name = name };
        foreach (var malformed in new[]
        {
            ReadOnly() with { TaskNetwork = (TaskNetworkMode)7 },
            ReadOnly() with { McpServers = [Server("")] },
            ReadOnly() with { McpServers = [Server(" ")] },
            ReadOnly() with { McpServers = [Server("Notes")] },
            ReadOnly() with { McpServers = [Server("no_tes")] },
            ReadOnly() with { McpServers = [Server("no-tes")] },
            ReadOnly() with { McpServers = [Server("nötes")] },
            ReadOnly() with { McpServers = [Server("ｎotes")] },
            ReadOnly() with { McpServers = [Server(new string('n', 17))] },
            ReadOnly() with { McpServers = [Notes, Notes with { AllowedTools = ["other"] }] },
            ReadOnly() with { McpServers = [.. Enumerable.Range(0, ComparisonWorkflow.MaxMcpServers + 1).Select(index => Server($"s{index}"))] },
            ReadOnly() with { McpServers = [Notes with { Command = default }] },
            ReadOnly() with { McpServers = [Notes with { Command = [] }] },
            ReadOnly() with { McpServers = [Notes with { Command = [""] }] },
            ReadOnly() with { McpServers = [Notes with { Command = [null!, "tools/notes.py"] }] },
            ReadOnly() with { McpServers = [null!] },
            ReadOnly() with { McpServers = [Notes with { Command = ["python3", "a\0b"] }] },
            ReadOnly() with { McpServers = [Notes with { Command = ["python3", "a\nb"] }] },
            ReadOnly() with { McpServers = [Notes with { Command = [.. Enumerable.Repeat("x", 17)] }] },
            ReadOnly() with { McpServers = [Notes with { Command = ["python3", new string('a', 1025)] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = default }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = [] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = [""] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = ["read note"] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = ["read.note"] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = ["*"] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = [new string('t', 41)] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = ["read_note", "read_note"] }] },
            ReadOnly() with { McpServers = [Notes with { AllowedTools = [.. Enumerable.Range(0, 17).Select(index => $"t{index}")] }] },
            ReadOnly() with { McpServers = [Notes with { Contract = "x\n" }] }
        })
        {
            Assert.Throws<ArgumentException>(() => workflow.SaveConfiguration(malformed));
            await Assert.ThrowsAsync<ArgumentException>(() => workflow.PrepareComparisonAsync(Strategies(malformed)));
        }
        foreach (var secret in new[]
        {
            Notes with { Command = ["python3", "--token=secret-token"] },
            Notes with { AllowedTools = ["secret-token"] },
            Server("secret-token"[..6]) with { Command = ["secret-token"] }
        })
        {
            Assert.Throws<UnsafeDraftException>(() => workflow.SaveConfiguration(ReadOnly() with { McpServers = [secret] }));
            await Assert.ThrowsAsync<UnsafeDraftException>(() => workflow.PrepareComparisonAsync(Strategies(ReadOnly() with { McpServers = [secret] })));
        }
        // Another service's credential would be persisted in saved and effective Configurations, so launch options that carry
        // one are refused until a separate, unsaved grant exists.
        foreach (string[] command in new[]
        {
            new[] { "python3", "server.py", "--token=other-secret" },
            ["python3", "server.py", "--api-key", "other-secret"],
            ["python3", "server.py", "-password=x"],
            ["env", "GITHUB_TOKEN=other-secret", "python3", "server.py"],
            ["python3", "server.py", "--Client-Secret=x"],
            ["python3", "server.py", "--auth-header", "Bearer x"]
        })
        {
            var credential = ReadOnly() with { McpServers = [Notes with { Command = [.. command] }] };
            Assert.Contains("credential", Assert.Throws<ArgumentException>(() => workflow.SaveConfiguration(credential)).Message);
            await Assert.ThrowsAsync<ArgumentException>(() => workflow.PrepareComparisonAsync(Strategies(credential)));
        }
        Assert.Empty(workflow.GetSavedConfigurations());
        Assert.Equal(0, preflights);
        // The largest accepted lists are saved for the runtime to verify.
        workflow.SaveConfiguration(ReadOnly() with
        {
            McpServers = [.. Enumerable.Range(0, ComparisonWorkflow.MaxMcpServers).Select(index => new McpServerSettings(
                new string('s', 15) + index, [.. Enumerable.Repeat(new string('a', 1024), 16)],
                [.. Enumerable.Range(0, 16).Select(tool => $"{new string('t', 38)}{tool:D2}")]))]
        });
    }

    [Fact]
    public async Task SavedTasksWhoseMcpServersAdmitDifferentToolsCannotShareAComparison()
    {
        // Each Task's servers are admitted from its own starting state, so a contract can differ between Tasks.
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(draft => KeepSettings(draft, contract: draft.Task.Prompt == "Second" ? "second" : "first")));
        var withMcp = Fixed("With MCP", "model-m") with { McpServers = [Notes] };
        await workflow.PrepareComparisonAsync(Draft with { Configurations = [withMcp] });
        var first = Assert.Single(workflow.GetSavedTasks());

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(
            new ComparisonDraft(Draft.Task with { Prompt = "Second" }, [withMcp], Repetitions: 1, OtherTasks: [first.Id])));

        Assert.Contains($"Saved Task {first.Id}", refusal.Message);
        Assert.Contains("MCP", refusal.Message);
        var same = await workflow.PrepareComparisonAsync(
            new ComparisonDraft(Draft.Task with { Prompt = "Third" }, [withMcp], Repetitions: 1, OtherTasks: [first.Id]));
        Assert.Equal(2, same.Tasks.Length);
    }

    [Fact]
    public async Task OptionalExternalPathsWarnBeforeLaunchWithoutPresentingInferenceAsTaskAccess()
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft => KeepSettings(draft)));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(Fixed("Defaults", "model-d"),
            Fixed("Local MCP", "model-m") with { McpServers = [Notes] },
            Fixed("Web", "model-w") with { WebTools = true },
            Fixed("Allowlisted", "model-a") with { TaskNetwork = TaskNetworkMode.Allowlisted }));

        Assert.Equal(["Local MCP", "Web", "Allowlisted"], comparison.LaunchWarnings.Select(warning => warning.ConfigurationId));
        Assert.All(comparison.LaunchWarnings, warning =>
        {
            Assert.Contains("external information", warning.Message);
            Assert.Contains("external side effects", warning.Message);
            Assert.Contains("model provider", warning.Message);
            Assert.Contains("not Task network access", warning.Message);
        });
        Assert.Contains("MCP server notes", comparison.LaunchWarnings[0].Message);
        Assert.Contains("web tools", comparison.LaunchWarnings[1].Message);
        Assert.Contains("Allowlisted Task networking", comparison.LaunchWarnings[2].Message);
    }

    [Fact]
    public void ConfigurationControlsComeFromTheRuntimeAdapter()
    {
        ImmutableArray<ConfigurationControl> controls = [new("Tool: view", ControlSupport.Verified, "Host-owned.")];
        using (var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(KeepSettings, Controls: controls)))
        {
            Assert.Equal(controls, workflow.GetConfigurationControls());
        }
        using var unconfigured = new ComparisonWorkflow(_history, NoExecution, NoEvaluation);
        Assert.Empty(unconfigured.GetConfigurationControls());
    }

    // Mirrors the real matrix: only restrictions the exact tool-set check confirms are Verified; requested-off context is not.
    private static readonly ImmutableArray<ConfigurationControl> AdvancedControls =
    [
        new("Memory: off", ControlSupport.Unverified, "Requested off; suppression unverified.", Option: new(AdvancedSdkControl.Memory, false)),
        new("Memory: on", ControlSupport.Unsupported, "Not offered.", Option: new(AdvancedSdkControl.Memory, true)),
        new("Skills: off", ControlSupport.Unverified, "Requested off; suppression unverified.", Option: new(AdvancedSdkControl.Skills, false)),
        new("Tool search: off", ControlSupport.Verified, "Tool set checked.", Option: new(AdvancedSdkControl.ToolSearch, false)),
        new("Agent delegation: off", ControlSupport.Verified, "Tool set checked.", Option: new(AdvancedSdkControl.AgentDelegation, false)),
        new("Citations: on", ControlSupport.Experimental, "SDK experimental.", Option: new(AdvancedSdkControl.Citations, true))
    ];

    [Fact]
    public async Task TwoConfigurationsRepeatedRunsKeepTheirOwnAdvancedSnapshotsFromIdenticalSeeds()
    {
        var first = new AdvancedSdkSettings([new(AdvancedSdkControl.AgentDelegation, false)]);
        var second = new AdvancedSdkSettings([new(AdvancedSdkControl.ToolSearch, false), new(AdvancedSdkControl.AgentDelegation, false)]);
        var requests = new List<ExecutionRequest>();
        Guid comparisonId;
        using (var workflow = new ComparisonWorkflow(_history, new Executor((request, _) =>
        {
            requests.Add(request);
            // Each attempt "learns" something; no later attempt may receive it as input.
            return Task.FromResult(new ExecutionResult(RunOutcome.Finished, Artifacts: new($"remembered-{requests.Count}"),
                Cleanup: CleanupStatus.Verified));
        }), NoEvaluation, new Preflight(KeepSettings, Controls: AdvancedControls)))
        {
            var comparison = await workflow.PrepareComparisonAsync(Strategies(
                Fixed("Delegation off", "model-a") with { Advanced = first },
                Fixed("Search and delegation off", "model-b") with { Advanced = second }) with { Repetitions = 2 });
            comparisonId = comparison.Id;
            Assert.True(first.HasSameInputs(comparison.Configurations[0].Advanced));
            Assert.True(second.HasSameInputs(comparison.Configurations[1].Advanced));
            await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);
        }

        Assert.Equal(4, requests.Count);
        Assert.Single(requests.Select(request => (request.StartingCommit, request.PreparedState, request.PreparedEnvironment,
            request.Prompt, request.Timeout, request.BaselineIdentity)).Distinct());
        foreach (var group in requests.GroupBy(request => request.Configuration.Id))
        {
            var expected = group.Key == "Delegation off" ? first : second;
            Assert.Equal(2, group.Count());
            Assert.All(group, request => Assert.True(expected.HasSameInputs(request.Configuration.Advanced)));
        }
        Assert.All(requests, request =>
            Assert.DoesNotContain("remembered-", System.Text.Json.JsonSerializer.Serialize(request with { Events = null })));

        using var restarted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(KeepSettings, Controls: AdvancedControls));
        var reopened = restarted.GetComparison(comparisonId);
        Assert.True(first.HasSameInputs(reopened.Configurations[0].Advanced));
        Assert.True(second.HasSameInputs(reopened.Configurations[1].Advanced));
        var rerun = await restarted.PrepareRerunAsync(comparisonId);
        Assert.True(first.HasSameInputs(rerun.Configurations[0].Advanced));
        Assert.True(second.HasSameInputs(rerun.Configurations[1].Advanced));
    }

    [Theory]
    [InlineData(AdvancedSdkControl.Memory, true, "Unsupported")]
    [InlineData(AdvancedSdkControl.Memory, false, "Unverified")]
    [InlineData(AdvancedSdkControl.Skills, false, "Unverified")]
    [InlineData(AdvancedSdkControl.Citations, true, "Experimental")]
    [InlineData(AdvancedSdkControl.Retrieval, false, "Unverified")]
    public async Task UnverifiedAdvancedRequestBlocksBeforePreparationWithoutFallback(AdvancedSdkControl control, bool enabled,
        string support)
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(_ => throw new InvalidOperationException("Preparation must not start."), Controls: AdvancedControls));
        var failure = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareComparisonAsync(Strategies(
            Fixed("Defaults", "model-d"), Fixed("Requested", "model-r") with { Advanced = new([new(control, enabled)]) })));

        Assert.Contains(support, failure.Message);
        Assert.Contains("Requested", failure.Message);
        Assert.Empty(workflow.GetSavedTasks());
        Assert.Empty(workflow.GetComparisons());
    }

    [Fact]
    public async Task SelectedInstructionsNeedAVerifiedRuntimeControl()
    {
        var draft = Strategies(Fixed("Instructed", "model-i") with { Advanced = new(Instructions: "Prefer small diffs.") });
        using (var refused = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(KeepSettings, Controls: AdvancedControls)))
        {
            Assert.Contains("instructions", (await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
                refused.PrepareComparisonAsync(draft))).Message);
        }
        using var admitted = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(KeepSettings,
            Controls: [.. AdvancedControls, new(AdvancedSdkSettings.InstructionsControl, ControlSupport.Verified, "Admitted.")]));
        var comparison = await admitted.PrepareComparisonAsync(draft);
        Assert.Equal("Prefer small diffs.", comparison.Configurations[0].Advanced?.Instructions);
        Assert.Equal("Prefer small diffs.", admitted.GetComparison(comparison.Id).Configurations[0].Advanced?.Instructions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdapterThatDropsOrChangesAdvancedRequestsIsRefused(bool change)
    {
        var requested = new AdvancedSdkSettings([new(AdvancedSdkControl.AgentDelegation, false)]);
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft => KeepSettings(draft) with
        {
            Configurations = [.. KeepSettings(draft).Configurations.Select(configuration => configuration with
            {
                Advanced = change ? new([new(AdvancedSdkControl.ToolSearch, false)]) : null
            })]
        }, Controls: AdvancedControls));

        var failure = await Assert.ThrowsAsync<ComparisonBlockedException>(() =>
            workflow.PrepareComparisonAsync(Strategies(Fixed("Delegation off", "model-m") with { Advanced = requested })));
        Assert.Contains("changed a requested Configuration setting", failure.Message);
        Assert.Contains("not substituted", failure.Message);
        Assert.Empty(workflow.GetComparisons());
    }

    [Fact]
    public async Task EmptyAdvancedRequestsAreTheSameAsNoneAndAdaptersMayReportEitherForm()
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft => KeepSettings(draft) with
        {
            Configurations = [.. KeepSettings(draft).Configurations.Select(configuration => configuration with { Advanced = new(Options: []) })]
        }));
        var comparison = await workflow.PrepareComparisonAsync(Strategies(Fixed("Defaults", "model-d") with { Advanced = new() }));
        Assert.True(new AdvancedSdkSettings().HasSameInputs(comparison.Configurations[0].Advanced));
    }

    [Fact]
    public async Task CredentialInSelectedInstructionsIsNeverSavedOrPrepared()
    {
        const string secret = "synthetic-registered-secret";
        var preflight = new Preflight(_ => throw new InvalidOperationException("Preparation must not start."), Secret: secret,
            Controls: [new(AdvancedSdkSettings.InstructionsControl, ControlSupport.Verified, "Admitted.")]);
        using (var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, preflight))
        {
            var unsafeDraft = Fixed("Instructed", "model-i") with { Advanced = new(Instructions: $"Use {secret} for access.") };
            var saved = Assert.Throws<UnsafeDraftException>(() => workflow.SaveConfiguration(unsafeDraft));
            Assert.DoesNotContain(secret, saved.Message);
            var prepared = await Assert.ThrowsAsync<UnsafeDraftException>(() => workflow.PrepareComparisonAsync(Strategies(unsafeDraft)));
            Assert.DoesNotContain(secret, prepared.Message);
            Assert.Empty(workflow.GetSavedConfigurations());
        }
        Assert.All(Directory.EnumerateFiles(_history, "*", SearchOption.AllDirectories),
            file => Assert.DoesNotContain(secret, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file))));
    }

    [Fact]
    public void SavedConfigurationKeepsValidAdvancedRequestsAndRefusesInvalidOnes()
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(KeepSettings));
        var requested = new AdvancedSdkSettings([new(AdvancedSdkControl.Memory, false)], "Line one\r\n\tLine two");
        var saved = workflow.SaveConfiguration(Fixed("Explicit", "model-e") with { Advanced = requested });
        Assert.True(requested.HasSameInputs(Assert.Single(workflow.GetSavedConfigurations()).Draft.Advanced));
        Assert.Equal(saved.Id, workflow.GetSavedConfigurations()[0].Id);

        foreach (var invalid in new AdvancedSdkSettings[]
        {
            new([new(AdvancedSdkControl.Unspecified, true)]),
            new([new((AdvancedSdkControl)99, false)]),
            new([new(AdvancedSdkControl.Memory, false), new(AdvancedSdkControl.Memory, true)]),
            new(Instructions: " "),
            new(Instructions: new string('x', AdvancedSdkSettings.MaxInstructionLength + 1))
        })
        {
            Assert.Throws<ArgumentException>(() => workflow.SaveConfiguration(Fixed("Invalid", "model-x") with { Advanced = invalid }));
        }
        Assert.Single(workflow.GetSavedConfigurations());
    }
    private static PreparedComparison KeepSettings(ComparisonDraft draft) => KeepSettings(draft, contract: null);

    private static PreparedComparison KeepSettings(ComparisonDraft draft, string? contract) => Prepare(draft) with
    {
        Configurations = [.. draft.Configurations.Select(configuration => new Configuration(configuration.Name, configuration.Strategy,
            configuration.AvailableTools.IsDefault ? ["bash", "create", "edit", "glob", "grep", "view"]
                : [.. configuration.AvailableTools.Order(StringComparer.Ordinal)],
            ["blocked"], [], configuration.DeniedTools.IsDefault ? [] : [.. configuration.DeniedTools], configuration.ReasoningEffort,
            configuration.TaskNetwork, configuration.WebTools,
            configuration.McpServers.IsDefault ? default : [.. configuration.McpServers.Select(server => server with { Contract = contract })],
            configuration.Advanced))]
    };

    private const string PinnedImage = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        + "@sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private static ComparisonDraft Draft => new(new("fixture-path", "fixture-ref", "Implement the sample", "python3",
        "python3 -m compileall -q .", "trusted-check", ["sample.py", "expected"], new(TimeSpan.FromMinutes(10))), [new("fixture", new(ModelStrategyKind.Fixed, "fixture-model"))],
        Repetitions: 1);

    private static TaskPreparation Ready(string environment = PinnedImage, int baselineExitCode = 1) =>
        new(PreparationStatus.Ready, null, "pinned-commit", environment, "prepared-state", 0, baselineExitCode);

    private static PreparedComparison Prepare(ComparisonDraft draft) => Prepare(draft, Ready());

    private static PreparedComparison Prepare(ComparisonDraft draft, TaskPreparation preparation) => new(
        new("one-task", "pinned-commit", draft.Task.Prompt, preparation.Environment ?? PinnedImage, draft.Task.Limits.RunTimeout,
            TimeSpan.FromMinutes(2), [new("acceptance", draft.Task.AcceptanceCommand, Arguments: draft.Task.AcceptanceArguments)],
            draft.Task.RepositoryPath, "pinned-baseline", SetupCommand: draft.Task.SetupCommand, PreparedState: preparation.PreparedState),
        [.. draft.Configurations.Select(configuration => new Configuration(configuration.Name, configuration.Strategy, ["edit"], ["blocked"], []))],
        preparation);

    private static TaskDefinition NewTask(string id, params AcceptanceCheck[] checks) =>
        new(id, $"commit-{id}", "Controlled prompt", "fixture", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1), [.. checks]);

    private static Executor Returns(ExecutionResult result) => new((_, _) => Task.FromResult(result));
    private static Evaluator Evaluate(Func<EvaluationRequest, IReadOnlyList<CommandReport>> run) => new(run);
    private static Executor NoExecution => new((_, _) => throw new InvalidOperationException("Unexpected fake execution."));
    private static Evaluator NoEvaluation => Evaluate(_ => throw new InvalidOperationException("Unexpected fake Evaluation."));

    public void Dispose() => Directory.Delete(_history, recursive: true);

    private sealed class Throwing : IProgress<RunEvent>
    {
        public void Report(RunEvent value) => throw new InvalidOperationException("Observer failure.");
    }

    private sealed class Collect(List<RunEvent> events) : IProgress<RunEvent>
    {
        public void Report(RunEvent value) => events.Add(value);
    }

    private sealed record Executor(Func<ExecutionRequest, CancellationToken, Task<ExecutionResult>> Run) : IRunExecutor
    {
        public ExecutionResult? Recovered { get; init; }

        public Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken) =>
            Run(request, cancellationToken);

        public ExecutionResult? RecoverTelemetry(Guid runId) => Recovered;
    }

    private sealed record Evaluator(Func<EvaluationRequest, IReadOnlyList<CommandReport>> Run) : IRunEvaluator
    {
        public Task<IReadOnlyList<CommandReport>> EvaluateAsync(EvaluationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(Run(request));
    }

    private sealed record Preflight(Func<ComparisonDraft, PreparedComparison> Prepare, Action<PreparedComparison>? Revalidate = null,
        ImmutableArray<StrategyAvailability> Strategies = default, string? Secret = null,
        ImmutableArray<ConfigurationControl> Controls = default) : IComparisonPreflight
    {
        public ImmutableArray<ConfigurationControl> DescribeControls() => Controls.IsDefault ? [] : Controls;

        public bool ContainsCredential(string? value) => Secret is not null && value?.Contains(Secret, StringComparison.Ordinal) == true;

        public Task<ImmutableArray<StrategyAvailability>> DiscoverStrategiesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Strategies);

        public Task<PreparedComparison> PrepareAsync(ComparisonDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(Prepare(draft));

        public Task RevalidateAsync(PreparedComparison run, CancellationToken cancellationToken)
        {
            Revalidate?.Invoke(run);
            return Task.CompletedTask;
        }
    }
}
