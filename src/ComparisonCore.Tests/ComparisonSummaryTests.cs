using System.Collections.Immutable;
using Xunit;

namespace ComparisonCore.Tests;

public sealed class ComparisonSummaryTests : IDisposable
{
    private readonly string _history = Directory.CreateTempSubdirectory("comparison-summary-").FullName;

    [Fact]
    public void UnstartedComparisonShowsPlannedGroupsWithoutInventingAFailureRate()
    {
        using var workflow = new ComparisonWorkflow(_history, new Executor(_ => throw new InvalidOperationException()),
            new Evaluator());
        var comparison = workflow.CreateComparison([NewTask("alpha"), NewTask("beta")],
            [Config("read-only", ["view"]), Config("editor", ["edit"])], repetitions: 2);

        string summary = Summarize(workflow, comparison);

        Assert.Contains("Configuration read-only: Fixed model; tools view", summary);
        Assert.Contains("Configuration editor: Fixed model; tools edit", summary);
        Assert.Contains("Task alpha / Configuration read-only", summary);
        Assert.Contains("Task beta / Configuration editor", summary);
        Assert.Contains("0 terminal / 2 planned; 0 in progress; 2 without a Run record", summary);
        Assert.Contains("Correctness: not available (0 with a verdict / 0 terminal)", summary);
        Assert.DoesNotContain("0%", summary);
    }

    [Fact]
    public void ConfigurationLinesShowAdvancedRequestsOnlyWhenSelected()
    {
        using var workflow = new ComparisonWorkflow(_history, new Executor(_ => throw new InvalidOperationException()),
            new Evaluator());
        var comparison = workflow.CreateComparison([NewTask("alpha")],
            [Config("plain", ["view"]), Config("explicit", ["view"]) with
            {
                Advanced = new([new(AdvancedSdkControl.Memory, false)], "Private instruction text")
            }], repetitions: 1);

        string summary = Summarize(workflow, comparison);

        Assert.DoesNotContain("advanced SDK controls", summary.Split('\n').Single(line => line.StartsWith("Configuration plain:")));
        Assert.Contains("advanced SDK controls Memory off, selected instructions (24 characters)", summary);
        Assert.DoesNotContain("Private instruction text", summary);
    }

    [Fact]
    public async Task MixedRunsUseOnlyKnownVerdictsAndKeepAllTerminalOutcomesVisible()
    {
        int attempt = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor(request =>
            request.Configuration.Id == "all-errors" ? new(RunOutcome.Error) : ++attempt switch
            {
                1 => new(RunOutcome.Error, Artifacts: new("pass")),
                2 => new(RunOutcome.Finished, Artifacts: new("fail")),
                3 => new(RunOutcome.TimedOut),
                _ => new(RunOutcome.Cancelled)
            }), new Evaluator());
        var comparison = workflow.CreateComparison([NewTask("alpha")],
            [Config("mixed", ["edit"]), Config("all-errors", ["edit"])], repetitions: 4);
        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        string summary = Summarize(workflow, comparison);

        Assert.Contains("Terminal outcomes: 1 Finished, 1 Error, 1 TimedOut, 1 Cancelled", summary);
        Assert.Contains("Correctness: 50% passed; 1 passed, 1 failed, 2 unavailable (2 with a verdict / 4 terminal)", summary);
        Assert.Contains("Terminal outcomes: 4 Error", summary);
        Assert.Contains("Correctness: not available (0 with a verdict / 4 terminal)", summary);
    }

    [Fact]
    public async Task RepetitionsShowSeparateDistributionsWithoutCombiningUnitsOrImputingMissingValues()
    {
        int attempt = 0;
        using var workflow = new ComparisonWorkflow(_history, new Executor(_ => ++attempt switch
        {
            1 => new(RunOutcome.Finished, new(0, 0), Timing: new(TimeSpan.Zero, TimeSpan.FromSeconds(2)),
                RuntimeUsage: new(0m, "units-a", false)),
            2 => new(RunOutcome.Error, new(OutputTokens: 7, IsPartial: true), Timing: new(TimeSpan.FromSeconds(3)),
                RuntimeUsage: new(2m, "units-a", true)),
            3 => new(RunOutcome.TimedOut, new(5, 5, CacheReadTokens: 4, ReasoningTokens: 2, IsPartial: true),
                Timing: new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(12)), RuntimeUsage: new(8m, "units-b")),
            _ => new(RunOutcome.Cancelled)
        }), new Evaluator());
        var comparison = workflow.CreateComparison([NewTask("alpha")], [Config("editor", ["edit"])], repetitions: 4);
        await workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount);

        string summary = Summarize(workflow, comparison);

        Assert.Contains("Agent elapsed: 3/4 terminal measured (1 Finished, 1 Error, 1 TimedOut); min 0 s, median 3 s, max 3 s", summary);
        Assert.Contains("API duration (reported calls only): 2/4 terminal measured (1 Finished, 1 TimedOut); min 2 s, median 7 s, max 12 s", summary);
        Assert.Contains("Total tokens (input + output): 2/4 terminal measured (1 Finished, 1 TimedOut); min 0, median 5, max 10; 1 partial", summary);
        Assert.Contains("Output tokens: 3/4 terminal measured (1 Finished, 1 Error, 1 TimedOut); min 0, median 5, max 7; 2 partial", summary);
        Assert.Contains("Runtime usage (units-a): 2/4 terminal measured (1 Finished, 1 Error); min 0, median 1, max 2; 1 partial", summary);
        Assert.Contains("Runtime usage (units-b): 1/4 terminal measured (1 TimedOut); min 8, median 8, max 8; 0 partial, 1 completeness unknown", summary);
        Assert.Contains("Setup duration: not available", summary);
        Assert.Contains("Evaluation duration: not available (0/4 terminal measured)", summary);
        Assert.Contains("Estimated cost: not available (no verified pricing conversion)", summary);
    }

    [Fact]
    public async Task InterruptedDispatchAndRecordedNotStartedSlotsRemainVisibleAfterReopening()
    {
        int dispatch = 0;
        using (var workflow = new ComparisonWorkflow(_history, new Executor(_ => ++dispatch == 2
            ? throw new IOException("Host failure during dispatch.")
            : new(RunOutcome.Finished, Artifacts: new("pass"))), new Evaluator()))
        {
            var comparison = workflow.CreateComparison([NewTask("alpha")], [Config("editor", ["edit"])], repetitions: 4);
            await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(comparison.Id, comparison.PlannedRunCount));
        }

        using var reopened = new ComparisonWorkflow(_history, new Executor(_ => throw new InvalidOperationException()),
            new Evaluator());
        string summary = Summarize(reopened, Assert.Single(reopened.GetComparisons()));

        Assert.Contains("4 terminal / 4 planned; 0 in progress; 0 without a Run record", summary);
        Assert.Contains("Terminal outcomes: 1 Finished, 2 Error, 1 Interrupted", summary);
        Assert.Contains("Not-started slots: 2 (included in terminal outcomes)", summary);
        Assert.Contains("Correctness: 100% passed; 1 passed, 0 failed, 3 unavailable (1 with a verdict / 4 terminal)", summary);
    }

    [Fact]
    public async Task SingleRunMovesFromInProgressToATerminalVerdictWithMeasuredZero()
    {
        string? during = null;
        Action observe = () => throw new InvalidOperationException("The Run was not scheduled.");
        using var workflow = new ComparisonWorkflow(_history, new Executor(_ =>
        {
            observe();
            return new(RunOutcome.Finished, Artifacts: new("fail"), Timing: new(TimeSpan.Zero));
        }), new Evaluator());
        var comparison = workflow.CreateComparison([NewTask("alpha")], [Config("editor", ["edit"])], repetitions: 1);
        observe = () => during = Summarize(workflow, comparison);
        await workflow.ExecuteAsync(comparison.Id, 1);

        Assert.Contains("0 terminal / 1 planned; 1 in progress; 0 without a Run record", during);
        Assert.Contains("Agent elapsed: not available (0/0 terminal measured)", during);
        string summary = Summarize(workflow, comparison);
        Assert.Contains("Correctness: 0% passed; 0 passed, 1 failed, 0 unavailable (1 with a verdict / 1 terminal)", summary);
        Assert.Contains("Agent elapsed: 1/1 terminal measured (1 Finished); min 0 s, median 0 s, max 0 s", summary);
        Assert.Contains("Total tokens (input + output): not available (0/1 terminal measured)", summary);
    }

    [Fact]
    public async Task EvaluationDurationIsMeasuredSeparatelyAndStaysUnavailableWhenEvaluationNeverRan()
    {
        var delay = TimeSpan.FromMilliseconds(40);
        int attempt = 0;
        using (var workflow = new ComparisonWorkflow(_history, new Executor(_ => ++attempt switch
            {
                1 => new(RunOutcome.Finished, Artifacts: new("pass"), Timing: new(TimeSpan.FromSeconds(3))),
                2 => new(RunOutcome.Finished, Artifacts: new("infrastructure")),
                _ => new(RunOutcome.TimedOut, Timing: new(TimeSpan.FromSeconds(5)))
            }), new Evaluator(delay)))
        {
            var created = workflow.CreateComparison([NewTask("alpha")], [Config("editor", ["edit"])], repetitions: 3);
            await workflow.ExecuteAsync(created.Id, created.PlannedRunCount);
        }

        using var reopened = new ComparisonWorkflow(_history, new Executor(_ => throw new InvalidOperationException()),
            new Evaluator());
        var comparison = Assert.Single(reopened.GetComparisons());
        var runs = reopened.GetRuns(comparison.Id).OrderBy(run => run.Sequence).ToArray();

        Assert.Equal(TimeSpan.FromSeconds(3), runs[0].Timing?.AgentElapsed);
        Assert.True(runs[0].Timing?.EvaluationElapsed >= delay);
        Assert.Null(runs[1].Timing?.AgentElapsed);
        Assert.True(runs[1].Timing?.EvaluationElapsed >= delay);
        Assert.NotNull(runs[1].Evaluation?.Diagnostic);
        Assert.Equal(TimeSpan.FromSeconds(5), runs[2].Timing?.AgentElapsed);
        Assert.Null(runs[2].Timing?.EvaluationElapsed);
        Assert.Contains("Evaluation duration: Not available", RunTelemetryPresentation.Describe(runs[2]));
        Assert.DoesNotContain("Evaluation duration: Not available", RunTelemetryPresentation.Describe(runs[0]));
        Assert.Contains("Evaluation duration: 2/3 terminal measured (2 Finished); min ", Summarize(reopened, comparison));
    }

    [Fact]
    public async Task EvaluationDurationIsKeptWhenEvaluationEndsWithAnUnexpectedFailure()
    {
        using var workflow = new ComparisonWorkflow(_history,
            new Executor(_ => new(RunOutcome.Finished, Artifacts: new("unexpected"))), new Evaluator(TimeSpan.FromMilliseconds(40)));
        var comparison = workflow.CreateComparison([NewTask("alpha")], [Config("editor", ["edit"])], repetitions: 1);

        await Assert.ThrowsAsync<IOException>(() => workflow.ExecuteAsync(comparison.Id, 1));

        var run = Assert.Single(workflow.GetRuns(comparison.Id));
        Assert.Equal(RunOutcome.Interrupted, run.Outcome);
        Assert.True(run.Timing?.EvaluationElapsed >= TimeSpan.FromMilliseconds(40));
    }

    [Fact]
    public void ConfigurationsThatDifferOnlyInNetworkWebOrMcpShowTheDifference()
    {
        using var workflow = new ComparisonWorkflow(_history, new Executor(_ => throw new InvalidOperationException()),
            new Evaluator());
        var comparison = workflow.CreateComparison([NewTask("alpha")],
        [
            Config("blocked", ["edit"]),
            Config("open", ["edit"]) with
            {
                TaskNetwork = TaskNetworkMode.Unrestricted, WebTools = true,
                McpServers = [new("docs", ["node", "server.js"], ["search", "read"]), new("db", ["db-mcp"], ["query"])]
            }
        ], repetitions: 1);

        string summary = Summarize(workflow, comparison);

        Assert.Contains("Configuration blocked: Fixed model; tools edit; permissions none; denied tools none; " +
            "reasoning effort model default; initial context none; Task network Blocked; web tools Off; MCP servers None", summary);
        Assert.Contains("Configuration open: Fixed model; tools edit; permissions none; denied tools none; " +
            "reasoning effort model default; initial context none; Task network Unrestricted; web tools On; " +
            "MCP servers docs: search, read (node server.js); db: query (db-mcp)", summary);
    }

    [Fact]
    public void SummaryKeepsAllGroupsAtTheThousandRunCapWithoutPoolingTasksOrConfigurations()
    {
        using var workflow = new ComparisonWorkflow(_history, new Executor(_ => throw new InvalidOperationException()),
            new Evaluator());
        var comparison = workflow.CreateComparison(Enumerable.Range(1, 10).Select(index => NewTask($"task-{index}")),
            Enumerable.Range(1, 10).Select(index => Config($"config-{index}", ["edit"])), repetitions: 10);
        var runs = Enumerable.Range(0, 1000).Select(index => new Run(
            Guid.NewGuid(), comparison.Id, index, index % 10, $"task-{index / 100 + 1}", $"config-{index / 10 % 10 + 1}",
            index < 990 ? RunOutcome.Error : RunOutcome.TimedOut));

        string summary = ComparisonSummary.Describe(comparison, runs);

        Assert.Equal(100, summary.Split('\n').Count(line => line == "10 terminal / 10 planned; 0 in progress; 0 without a Run record"));
        Assert.Contains("Task task-1 / Configuration config-1\n10 terminal / 10 planned; 0 in progress; 0 without a Run record" +
            "\nTerminal outcomes: 10 Error", summary);
        Assert.Contains("Task task-10 / Configuration config-10\n10 terminal / 10 planned; 0 in progress; 0 without a Run record" +
            "\nTerminal outcomes: 10 TimedOut", summary);
    }

    private static string Summarize(ComparisonWorkflow workflow, Comparison comparison) =>
        ComparisonSummary.Describe(comparison, workflow.GetRuns(comparison.Id));

    private static TaskDefinition NewTask(string id) =>
        new(id, $"commit-{id}", "Controlled prompt", "fixture", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1),
            [new("check", "trusted-check")]);

    private static Configuration Config(string id, ImmutableArray<string> tools) =>
        new(id, new(ModelStrategyKind.Fixed, "model"), tools, [], []);

    private sealed class Executor(Func<ExecutionRequest, ExecutionResult> execute) : IRunExecutor
    {
        public Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(execute(request));
    }

    private sealed class Evaluator(TimeSpan delay = default) : IRunEvaluator
    {
        public async Task<IReadOnlyList<CommandReport>> EvaluateAsync(EvaluationRequest request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return request.CodePatch switch
            {
                "infrastructure" => throw new RunInfrastructureException("Evaluation host failed."),
                "unexpected" => throw new IOException("Evaluation host vanished."),
                _ => [new("check", request.CodePatch == "fail" ? 1 : 0)]
            };
        }
    }

    public void Dispose() => Directory.Delete(_history, recursive: true);
}
