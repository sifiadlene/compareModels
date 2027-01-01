using Xunit;

namespace ComparisonCore.Tests;

public sealed class ComparisonDashboardTests
{
    [Fact]
    public void AgentResponseLinesAreNeverClassifiedAsPatchLines()
    {
        var lines = ComparisonDashboard.ClassifyPatch(
            "diff --git a/x b/x\r\n--- a/x\n+++ b/x\n@@ -1 +1 @@\n-old\n+new\n context",
            "+not a patch\n-also not\n@@ text");

        Assert.Equal(
        [
            PatchLineKind.File, PatchLineKind.File, PatchLineKind.File, PatchLineKind.Hunk, PatchLineKind.Removed,
            PatchLineKind.Added, PatchLineKind.Plain, PatchLineKind.File, PatchLineKind.Plain, PatchLineKind.Plain,
            PatchLineKind.Plain
        ], lines.Select(line => line.Kind));
        Assert.Equal("--- Agent response ---", lines[7].Text);
        Assert.Equal("+not a patch", lines[8].Text);
    }

    [Fact]
    public void AResponseMarkerInsideThePatchStaysAPatchLine()
    {
        var lines = ComparisonDashboard.ClassifyPatch("@@ -1,2 +1 @@\n--- Agent response ---\n+after", agentResponse: null);

        Assert.Equal([PatchLineKind.Hunk, PatchLineKind.Removed, PatchLineKind.Added], lines.Select(line => line.Kind));
    }

    [Fact]
    public void HunkLinesThatLookLikeFileHeadersStayAdditionsAndRemovals()
    {
        var lines = ComparisonDashboard.ClassifyPatch(
            "diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1,2 +1,2 @@\n---counter;\n+++counter;\ndiff --git a/y b/y\n--- a/y\n+++ b/y",
            agentResponse: null);

        Assert.Equal(
        [
            PatchLineKind.File, PatchLineKind.File, PatchLineKind.File, PatchLineKind.Hunk, PatchLineKind.Removed,
            PatchLineKind.Added, PatchLineKind.File, PatchLineKind.File, PatchLineKind.File
        ], lines.Select(line => line.Kind));
    }

    [Fact]
    public void HistoryFilterMatchesPromptsAndConfigurationsAndKeepsTheRequestedComparison()
    {
        var fixBug = NewComparison("Fix the login bug", "gpt");
        var docs = NewComparison("Write docs", "claude");
        var refactor = NewComparison("Refactor parser", "GPT-large");

        Assert.Equal([fixBug.Id, refactor.Id], Ids(ComparisonDashboard.FilterHistory([fixBug, docs, refactor], "gpt", requested: null)));
        Assert.Equal([docs.Id], Ids(ComparisonDashboard.FilterHistory([fixBug, docs, refactor], "  DOCS ", requested: null)));
        Assert.Equal([docs.Id, fixBug.Id, refactor.Id], Ids(ComparisonDashboard.FilterHistory([fixBug, docs, refactor], "gpt", docs.Id)));
        Assert.Equal([fixBug.Id, docs.Id], Ids(ComparisonDashboard.FilterHistory([fixBug, docs], "", Guid.NewGuid())));
    }

    private static Guid[] Ids(IEnumerable<Comparison> comparisons) => [.. comparisons.Select(comparison => comparison.Id)];

    [Fact]
    public void StatsUseOnlyTerminalRunsAndMedianOfMeasuredValues()
    {
        var stats = ComparisonDashboard.Stats(
        [
            NewRun("a", RunOutcome.Finished, Correctness.Passed, seconds: 2, tokens: 100),
            NewRun("a", RunOutcome.Finished, Correctness.Failed, seconds: 4, tokens: 300),
            NewRun("a", RunOutcome.Error, correctness: null, seconds: null, tokens: null),
            NewRun("a", RunOutcome.InProgress, Correctness.Passed, seconds: 100, tokens: 9000)
        ]);

        Assert.Equal(new RunGroupStats(1, 2, TimeSpan.FromSeconds(3), 200m), stats);
        Assert.Equal(new RunGroupStats(0, 0, null, null), ComparisonDashboard.Stats([NewRun("a", RunOutcome.Cancelled, null, null, null)]));
    }

    [Fact]
    public void HeadlinesPickTheBestConfigurationForEachMeasure()
    {
        var comparison = NewComparison("task", "a") with
        {
            Configurations = [.. NewComparison("task", "a").Configurations, .. NewComparison("task", "b").Configurations]
        };
        var headlines = ComparisonDashboard.Headlines(comparison,
        [
            NewRun("a", RunOutcome.Finished, Correctness.Passed, seconds: 2, tokens: 100),
            NewRun("a", RunOutcome.Finished, Correctness.Failed, seconds: 4, tokens: 300),
            NewRun("b", RunOutcome.Finished, Correctness.Passed, seconds: 10, tokens: 1500),
            NewRun("b", RunOutcome.Finished, Correctness.Passed, seconds: 6, tokens: 2500)
        ]);

        Assert.Equal("b", headlines.MostCorrect?.ConfigurationId);
        Assert.Equal("a", headlines.Fastest?.ConfigurationId);
        Assert.Equal("a", headlines.Leanest?.ConfigurationId);
        Assert.Equal(new RunGroupStats(2, 2, TimeSpan.FromSeconds(8), 2000m), headlines.MostCorrect?.Stats);
        Assert.Equal(new DashboardHeadlines(null, null, null), ComparisonDashboard.Headlines(comparison, []));
    }

    [Theory]
    [InlineData(999, "999")]
    [InlineData(2000, "2k")]
    [InlineData(1240, "1.2k")]
    [InlineData(150.5, "150.5")]
    public void TokenCountsAreCompact(double tokens, string expected) =>
        Assert.Equal(expected, ComparisonDashboard.CompactTokens((decimal)tokens));

    private static Run NewRun(string configuration, RunOutcome outcome, Correctness? correctness, int? seconds, long? tokens) =>
        new(Guid.NewGuid(), Guid.Empty, 0, 0, "task", configuration, outcome,
            Usage: tokens is null ? null : new(tokens, 0),
            Evaluation: correctness is null ? null : new([new("check", false, 0,
                correctness == Correctness.Passed ? CommandOutcome.Passed : CommandOutcome.Failed, [], null)], null),
            Timing: seconds is null ? null : new(TimeSpan.FromSeconds(seconds.Value)));

    private static Comparison NewComparison(string prompt, string configuration) => new(Guid.NewGuid(),
        [new("task", "commit", prompt, "environment", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), [])],
        [new(configuration, new(ModelStrategyKind.Fixed, "model"), [], [], [])], 1);
}
