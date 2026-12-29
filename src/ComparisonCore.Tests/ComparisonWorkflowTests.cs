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

    [Theory]
    [InlineData("A prepared image is missing.")]
    [InlineData("Blocked task networking could not be verified.")]
    [InlineData("The acceptance command could not launch.")]
    public async Task PreflightRefusalCannotCreateAnApprovableRun(string reason)
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(_ => throw new ComparisonBlockedException(reason)));

        var failure = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(Draft));
        Assert.Equal(reason, failure.Message);
        Assert.Empty(workflow.GetComparisons());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardedOrReplacedReviewNeverDispatches(bool replace)
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(Prepare));
        var first = await workflow.PrepareSingleRunAsync(Draft);
        if (replace)
        {
            await workflow.PrepareSingleRunAsync(Draft with { Task = Draft.Task with { Prompt = "Edited after review" } });
        }
        else
        {
            workflow.DiscardSingleRunReview();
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
        var comparison = await workflow.PrepareSingleRunAsync(Draft);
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
            comparisonId = (await workflow.PrepareSingleRunAsync(draft)).Id;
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

        var tagged = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(Draft));
        Assert.Contains("immutable digest", tagged.Message);
        Assert.Empty(workflow.GetComparisons());
        Assert.Equal(PreparationStatus.Blocked, Assert.Single(workflow.GetSavedTasks()).Preparation.Status);

        environment = PinnedImage;
        await workflow.PrepareSingleRunAsync(Draft);
        var saved = workflow.GetSavedTasks()[0];
        environment = rebuilt;
        var changed = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(Draft, saved.Id));
        Assert.Contains("retained image", changed.Message);
        Assert.Equal(PinnedImage, workflow.GetSavedTask(saved.Id).Preparation.Environment);
        Assert.Single(workflow.GetComparisons());
    }

    [Fact]
    public async Task CredentialBearingDraftIsNeverSaved()
    {
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation,
            new Preflight(_ => throw new UnsafeDraftException("The draft contains the configured Copilot credential.")));

        await Assert.ThrowsAsync<UnsafeDraftException>(() => workflow.PrepareSingleRunAsync(Draft));
        Assert.Empty(workflow.GetSavedTasks());
    }

    [Fact]
    public async Task ReopenedTaskReusesItsResolvedCommitImageAndPreparedState()
    {
        const string rebuilt = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
            + "@sha256:4444444444444444444444444444444444444444444444444444444444444444";
        var reviews = new List<SingleRunDraft>();
        Func<SingleRunDraft, PreparedRun> next = Prepare;
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(draft =>
        {
            reviews.Add(draft);
            return next(draft);
        }));
        await workflow.PrepareSingleRunAsync(Draft);
        var saved = Assert.Single(workflow.GetSavedTasks());
        Assert.Equal("pinned-commit", saved.Draft.Commit);
        Assert.Null(reviews[0].RetainedState);

        next = _ => throw new ComparisonBlockedException("The repository is temporarily unavailable.");
        var reopened = Draft with { Task = saved.Draft with { Packages = " python3  " } };
        await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(reopened, saved.Id));
        Assert.Equal("prepared-state", reviews[1].RetainedState);
        var blocked = workflow.GetSavedTask(saved.Id).Preparation;
        Assert.Equal((PreparationStatus.Blocked, PinnedImage, "prepared-state"), (blocked.Status, blocked.Environment, blocked.PreparedState));

        next = draft => Prepare(draft, Ready(rebuilt));
        var changed = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(reopened, saved.Id));
        Assert.Contains("retained image", changed.Message);
        next = draft => Prepare(draft, Ready() with { PreparedState = "regenerated-state" });
        var regenerated = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(reopened, saved.Id));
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

        var refusal = await Assert.ThrowsAsync<TaskPreparationException>(() => workflow.PrepareSingleRunAsync(Draft));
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

        var refusal = await Assert.ThrowsAnyAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(Draft));
        Assert.Contains(thrown ? "Add python3" : "baseline Evaluation did not complete", refusal.Message);
        Assert.Empty(workflow.GetComparisons());
        var saved = Assert.Single(workflow.GetSavedTasks());
        Assert.Null(saved.Preparation.BaselineExitCode);
        Assert.Equal(thrown ? PreparationStatus.EvaluatorUnavailable : PreparationStatus.Blocked, saved.Preparation.Status);

        using var failing = new ComparisonWorkflow(Path.Combine(_history, "failing"), NoExecution, NoEvaluation,
            new Preflight(draft => Prepare(draft, Ready(baselineExitCode: 1))));
        Assert.Equal(1, (await failing.PrepareSingleRunAsync(Draft)).PlannedRunCount);
        Assert.Equal(1, Assert.Single(failing.GetSavedTasks()).Preparation.BaselineExitCode);
    }

    [Theory]
    [InlineData(2, null, 10)]
    [InlineData(null, 2048, 10)]
    [InlineData(null, null, 30)]
    public async Task LimitsThatTheRunCannotCarryBlockLaunch(int? cpu, int? memory, int minutes)
    {
        var draft = Draft with { Task = Draft.Task with { Limits = new(TimeSpan.FromMinutes(minutes), cpu, memory) } };
        using var workflow = new ComparisonWorkflow(_history, NoExecution, NoEvaluation, new Preflight(Prepare));

        var refusal = await Assert.ThrowsAsync<ComparisonBlockedException>(() => workflow.PrepareSingleRunAsync(draft));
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
            var comparison = await workflow.PrepareSingleRunAsync(Draft);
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
        var comparison = await workflow.PrepareSingleRunAsync(Draft);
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
        var comparison = await workflow.PrepareSingleRunAsync(Draft);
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
            var comparison = await workflow.PrepareSingleRunAsync(Draft);
            id = comparison.Id;
            await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(id, comparison.PlannedRunCount));
            Assert.Equal(RunOutcome.InProgress, Assert.Single(workflow.GetRuns(id)).Outcome);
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
            id = (await workflow.PrepareSingleRunAsync(Draft)).Id;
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

        var run = Assert.Single(workflow.GetRuns(comparison.Id));
        Assert.Equal(RunOutcome.Cancelled, run.Outcome);
        Assert.Equal(UsageCompleteness.Partial, run.Usage?.Completeness);
        Assert.Equal("partial response", workflow.GetArtifacts(run.Id).Transcript);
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

    private const string PinnedImage = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        + "@sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private static SingleRunDraft Draft => new(new("fixture-path", "fixture-ref", "Implement the sample", "python3",
        "python3 -m compileall -q .", "trusted-check", ["sample.py", "expected"], new(TimeSpan.FromMinutes(10))), "fixture-model");

    private static TaskPreparation Ready(string environment = PinnedImage, int baselineExitCode = 1) =>
        new(PreparationStatus.Ready, null, "pinned-commit", environment, "prepared-state", 0, baselineExitCode);

    private static PreparedRun Prepare(SingleRunDraft draft) => Prepare(draft, Ready());

    private static PreparedRun Prepare(SingleRunDraft draft, TaskPreparation preparation) => new(
        new("one-task", "pinned-commit", draft.Task.Prompt, preparation.Environment ?? PinnedImage, TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(2), [new("acceptance", draft.Task.AcceptanceCommand, Arguments: draft.Task.AcceptanceArguments)],
            draft.Task.RepositoryPath, "pinned-baseline", SetupCommand: draft.Task.SetupCommand, PreparedState: preparation.PreparedState),
        new("one-configuration", new(ModelStrategyKind.Fixed, draft.ModelId), ["edit"], ["blocked"], []), preparation);

    private static TaskDefinition NewTask(string id, params AcceptanceCheck[] checks) =>
        new(id, $"commit-{id}", "Controlled prompt", "fixture", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1), [.. checks]);

    private static Executor Returns(ExecutionResult result) => new((_, _) => Task.FromResult(result));
    private static Evaluator Evaluate(Func<EvaluationRequest, IReadOnlyList<CommandReport>> run) => new(run);
    private static Executor NoExecution => new((_, _) => throw new InvalidOperationException("Unexpected fake execution."));
    private static Evaluator NoEvaluation => Evaluate(_ => throw new InvalidOperationException("Unexpected fake Evaluation."));

    public void Dispose() => Directory.Delete(_history, recursive: true);

    private sealed record Executor(Func<ExecutionRequest, CancellationToken, Task<ExecutionResult>> Run) : IRunExecutor
    {
        public Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken) =>
            Run(request, cancellationToken);
    }

    private sealed record Evaluator(Func<EvaluationRequest, IReadOnlyList<CommandReport>> Run) : IRunEvaluator
    {
        public Task<IReadOnlyList<CommandReport>> EvaluateAsync(EvaluationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(Run(request));
    }

    private sealed record Preflight(Func<SingleRunDraft, PreparedRun> Prepare, Action<PreparedRun>? Revalidate = null) : ISingleRunPreflight
    {
        public Task<PreparedRun> PrepareAsync(SingleRunDraft draft, CancellationToken cancellationToken) =>
            Task.FromResult(Prepare(draft));

        public Task RevalidateAsync(PreparedRun run, CancellationToken cancellationToken)
        {
            Revalidate?.Invoke(run);
            return Task.CompletedTask;
        }
    }
}
