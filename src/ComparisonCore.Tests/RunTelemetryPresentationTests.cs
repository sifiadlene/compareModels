using Xunit;

namespace ComparisonCore.Tests;

public sealed class RunTelemetryPresentationTests
{
    [Fact]
    public void SeparatesTimingsTokenSubsetsRuntimeUnitsAndUnavailablePricing()
    {
        var run = new Run(Guid.Empty, Guid.Empty, 0, 0, "task", "configuration", RunOutcome.Error,
            Usage: new(10, 0, 4, null, 2, IsPartial: true, Attribution:
            [
                new("observed", InputTokens: 10, OutputTokens: 0),
                new(AgentId: "delegate", CacheReadTokens: 4, ReasoningTokens: 2)
            ]),
            Timing: new(TimeSpan.FromSeconds(192.3556763), TimeSpan.FromSeconds(10.3556763)),
            RuntimeUsage: new(1_234_567_890m, "nano-AIU", true));

        var display = RunTelemetryPresentation.Describe(run);
        Assert.Contains("Agent elapsed: 3 min 12.36 s\nAPI duration (reported calls only): 10.36 s\nFirst-token latency (one reported call): Not available", display);
        Assert.Contains("Token usage (Partial): input 10, output 0, reasoning 2, cache read 4, cache write Not available", display);
        Assert.Contains("Model observed (agent not reported): input 10, output 0", display);
        Assert.Contains("Model not reported (agent delegate):", display);
        Assert.Contains("Runtime usage: 1234567890 nano-AIU (partial)", display);
        Assert.Contains("Estimated cost: Not available", display);
        Assert.DoesNotContain("$", display);
    }

    [Theory]
    [InlineData(null, "completeness unknown")]
    [InlineData(false, "complete")]
    public void PreservesReportedZeroAndDoesNotPriceUnknownOrChangedUnits(bool? partial, string label)
    {
        var run = new Run(Guid.Empty, Guid.Empty, 0, 0, "task", "configuration", RunOutcome.Finished,
            Timing: new(FirstTokenLatency: TimeSpan.Zero), RuntimeUsage: new(0m, "other runtime units", partial));
        var display = RunTelemetryPresentation.Describe(run);

        Assert.Contains("Agent elapsed: Not available\nAPI duration (reported calls only): Not available\nFirst-token latency (one reported call): 0 s", display);
        Assert.Contains("Token usage: Not available", display);
        Assert.Contains($"Runtime usage: 0 other runtime units ({label})", display);
        Assert.Contains("Estimated cost: Not available", display);
    }

    [Fact]
    public void MissingUsageDoesNotReadAsZero()
    {
        var run = new Run(Guid.Empty, Guid.Empty, 0, 0, "task", "configuration", RunOutcome.Cancelled);
        Assert.Contains("Runtime usage: Not available", RunTelemetryPresentation.Describe(run));
    }
}
