using System.Collections.Immutable;
using System.Text;

namespace ComparisonCore;

public static class ComparisonSummary
{
    public static string Describe(Comparison comparison, IEnumerable<Run> runs)
    {
        var groups = runs.ToLookup(run => (run.TaskId, run.ConfigurationId));
        var text = new StringBuilder("Comparison summary");
        foreach (var configuration in comparison.Configurations)
        {
            text.Append($"\nConfiguration {configuration.Id}: {configuration.Strategy.Kind} {configuration.Strategy.ModelId}; " +
                $"tools {List(configuration.Tools)}; permissions {List(configuration.Permissions)}; " +
                $"denied tools {List(configuration.DeniedTools)}; reasoning effort {configuration.ReasoningEffort ?? "model default"}; " +
                $"initial context {List(configuration.InitialContext)}; Task network {ConfigurationText.Network(configuration)}; " +
                $"web tools {ConfigurationText.Web(configuration)}; " +
                $"MCP servers {ConfigurationText.Mcp(configuration).ReplaceLineEndings("; ")}" +
                (configuration.Advanced is { IsEmpty: false } ? $"; advanced SDK controls {ConfigurationText.Advanced(configuration)}" : ""));
        }
        foreach (var task in comparison.Tasks)
        {
            foreach (var configuration in comparison.Configurations)
            {
                var group = groups[(task.Id, configuration.Id)].ToArray();
                var terminal = group.Where(run => run.Outcome != RunOutcome.InProgress).ToArray();
                text.Append($"\n\nTask {task.Id} / Configuration {configuration.Id}\n" +
                    $"{terminal.Length} terminal / {comparison.Repetitions} planned; {group.Length - terminal.Length} in progress; " +
                    $"{comparison.Repetitions - group.Length} without a Run record");
                text.Append("\nTerminal outcomes: ").Append(terminal.Length == 0 ? "none" :
                    Outcomes(terminal.Select(run => run.Outcome)));
                // Older history records undispatched slots as terminal Runs with this workflow diagnostic.
                int notStarted = terminal.Count(run => run.AgentOutcome is null &&
                    run.Diagnostic?.StartsWith("Not started:", StringComparison.Ordinal) == true);
                if (notStarted > 0)
                {
                    text.Append($"\nNot-started slots: {notStarted} (included in terminal outcomes)");
                }
                AppendCorrectness(text, terminal);
                AppendTelemetry(text, terminal);
            }
        }
        return text.ToString();
    }

    private static void AppendCorrectness(StringBuilder text, Run[] terminal)
    {
        var verdicts = terminal.Select(run => run.Evaluation?.Correctness ?? Correctness.Unavailable).ToArray();
        int passed = verdicts.Count(verdict => verdict == Correctness.Passed);
        int failed = verdicts.Count(verdict => verdict == Correctness.Failed);
        int evaluated = passed + failed;
        text.Append("\nCorrectness: ").Append(evaluated == 0 ? "not available" :
            FormattableString.Invariant($"{100m * passed / evaluated:0.#}% passed; {passed} passed, {failed} failed, {terminal.Length - evaluated} unavailable"))
            .Append($" ({evaluated} with a verdict / {terminal.Length} terminal)");
    }

    private static void AppendTelemetry(StringBuilder text, Run[] terminal)
    {
        text.Append("\nSetup duration: not available (setup runs once in preflight and is not recorded)");
        Timing("Agent elapsed", run => run.Timing?.AgentElapsed);
        Timing("API duration (reported calls only)", run => run.Timing?.ApiDuration);
        Timing("First-token latency (one reported call)", run => run.Timing?.FirstTokenLatency);
        Timing("Evaluation duration", run => run.Timing?.EvaluationElapsed);

        Tokens("Total tokens (input + output)", usage => usage?.TotalTokens);
        Tokens("Input tokens", usage => usage?.InputTokens);
        Tokens("Output tokens", usage => usage?.OutputTokens);
        Tokens("Reasoning tokens", usage => usage?.ReasoningTokens);
        Tokens("Cache read tokens", usage => usage?.CacheReadTokens);
        Tokens("Cache write tokens", usage => usage?.CacheWriteTokens);

        var units = terminal.Select(run => run.RuntimeUsage).OfType<ReportedRuntimeUsage>()
            .Select(usage => usage.Unit).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (units.Length == 0)
        {
            text.Append($"\nRuntime usage: not available (0/{terminal.Length} terminal measured)");
        }
        foreach (var unit in units)
        {
            AppendDistribution(text, $"Runtime usage ({unit})", terminal.Select(run =>
                run.RuntimeUsage is { } usage && usage.Unit == unit
                    ? (run.Outcome, (decimal?)usage.Quantity, usage.IsPartial) : (run.Outcome, null, null)),
                Number, showCompleteness: true);
        }
        text.Append("\nEstimated cost: not available (no verified pricing conversion)");

        void Timing(string label, Func<Run, TimeSpan?> select) => AppendDistribution(text, label,
            terminal.Select(run => (run.Outcome, (decimal?)select(run)?.Ticks, (bool?)null)),
            ticks => RunTelemetryPresentation.Duration(TimeSpan.FromTicks((long)ticks)));

        void Tokens(string label, Func<ReportedUsage?, long?> select) => AppendDistribution(text, label,
            terminal.Select(run => (run.Outcome, (decimal?)select(run.Usage),
                (bool?)(run.Usage?.Completeness == UsageCompleteness.Partial))),
            Number, showCompleteness: true);
    }

    private static void AppendDistribution(StringBuilder text, string label,
        IEnumerable<(RunOutcome Outcome, decimal? Value, bool? IsPartial)> rows,
        Func<decimal, string> format, bool showCompleteness = false)
    {
        int total = 0;
        var measured = new List<(RunOutcome Outcome, decimal Value, bool? IsPartial)>();
        foreach (var row in rows)
        {
            total++;
            if (row.Value is >= 0 and decimal value)
            {
                measured.Add((row.Outcome, value, row.IsPartial));
            }
        }
        text.Append($"\n{label}: ");
        if (measured.Count == 0)
        {
            text.Append($"not available (0/{total} terminal measured)");
            return;
        }
        var values = measured.Select(row => row.Value).Order().ToArray();
        decimal lower = values[(values.Length - 1) / 2], upper = values[values.Length / 2];
        decimal median = lower + (upper - lower) / 2;
        text.Append($"{values.Length}/{total} terminal measured ({Outcomes(measured.Select(row => row.Outcome))}); " +
            $"min {format(values[0])}, median {format(median)}, max {format(values[^1])}");
        if (showCompleteness)
        {
            text.Append($"; {measured.Count(row => row.IsPartial == true)} partial");
            int unknown = measured.Count(row => row.IsPartial is null);
            if (unknown > 0)
            {
                text.Append($", {unknown} completeness unknown");
            }
        }
    }

    private static string Outcomes(IEnumerable<RunOutcome> outcomes) =>
        string.Join(", ", outcomes.GroupBy(outcome => outcome).OrderBy(group => group.Key)
            .Select(group => $"{group.Count()} {group.Key}"));

    private static string Number(decimal value) => FormattableString.Invariant($"{value:G29}");

    private static string List(ImmutableArray<string> items) => items.IsDefaultOrEmpty ? "none" : string.Join(", ", items);
}
