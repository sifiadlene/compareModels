using System.Collections.Immutable;

namespace ComparisonCore;

public enum PatchLineKind { Plain, Added, Removed, Hunk, File }

/// <summary>A line of a retained patch preview. Only its leading characters select the display style.</summary>
public sealed record PatchLine(string Text, PatchLineKind Kind);

/// <summary>Display helpers for the results dashboard; every value comes from recorded Runs.</summary>
public static class ComparisonDashboard
{
    private const string AgentResponseMarker = "--- Agent response ---";

    /// <summary>Classifies patch lines; lines after the agent response marker are untrusted text and stay plain.</summary>
    public static ImmutableArray<PatchLine> ClassifyPatch(string text)
    {
        var lines = ImmutableArray.CreateBuilder<PatchLine>();
        bool patch = true;
        bool hunk = false;
        foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line == AgentResponseMarker)
            {
                patch = false;
                lines.Add(new(line, PatchLineKind.File));
                continue;
            }
            if (line.StartsWith("diff --git", StringComparison.Ordinal))
            {
                hunk = false;
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                hunk = true;
            }
            // Inside a hunk, "+++x" and "---x" are an added "++x" and a removed "--x", not file headers.
            lines.Add(new(line, !patch ? PatchLineKind.Plain
                : line.StartsWith("@@", StringComparison.Ordinal) ? PatchLineKind.Hunk
                : hunk && line.StartsWith('+') ? PatchLineKind.Added
                : hunk && line.StartsWith('-') ? PatchLineKind.Removed
                : line.StartsWith("diff --git", StringComparison.Ordinal) || line.StartsWith("+++", StringComparison.Ordinal)
                    || line.StartsWith("---", StringComparison.Ordinal) ? PatchLineKind.File
                : line.StartsWith('+') ? PatchLineKind.Added
                : line.StartsWith('-') ? PatchLineKind.Removed
                : PatchLineKind.Plain));
        }
        return lines.ToImmutable();
    }

    /// <summary>
    /// Comparisons whose Task prompts or Configuration IDs contain the filter. A requested Comparison (for example one that
    /// just ran) stays listed, first, even when the filter excludes it.
    /// </summary>
    public static ImmutableArray<Comparison> FilterHistory(IReadOnlyList<Comparison> comparisons, string filter, Guid? requested)
    {
        string text = filter.Trim();
        ImmutableArray<Comparison> rows = text.Length == 0 ? [.. comparisons] : [.. comparisons.Where(comparison =>
            comparison.Tasks.Any(task => task.Prompt.Contains(text, StringComparison.OrdinalIgnoreCase))
            || comparison.Configurations.Any(config => config.Id.Contains(text, StringComparison.OrdinalIgnoreCase)))];
        return requested is Guid id && !rows.Any(row => row.Id == id)
            && comparisons.FirstOrDefault(row => row.Id == id) is { } kept ? [kept, .. rows] : rows;
    }

    /// <summary>Correctness and medians of the terminal Runs; Runs without a value are left out rather than read as zero.</summary>
    public static RunGroupStats Stats(IEnumerable<Run> runs)
    {
        var terminal = runs.Where(run => run.Outcome != RunOutcome.InProgress).ToArray();
        int passed = terminal.Count(run => run.Evaluation?.Correctness == Correctness.Passed);
        int evaluated = passed + terminal.Count(run => run.Evaluation?.Correctness == Correctness.Failed);
        decimal? ticks = Median(terminal.Select(run => run.Timing?.AgentElapsed?.Ticks));
        return new(passed, evaluated, ticks is null ? null : TimeSpan.FromTicks((long)ticks.Value),
            Median(terminal.Select(run => run.Usage?.TotalTokens)));
    }

    /// <summary>The Configuration with the best Correctness rate, the lowest median agent time and the lowest median tokens.</summary>
    public static DashboardHeadlines Headlines(Comparison comparison, IReadOnlyCollection<Run> runs)
    {
        var rows = comparison.Configurations.Select(config =>
            new ConfigurationStats(config.Id, Stats(runs.Where(run => run.ConfigurationId == config.Id)))).ToArray();
        return new(
            rows.Where(row => row.Stats.Evaluated > 0).OrderByDescending(row => (double)row.Stats.Passed / row.Stats.Evaluated)
                .ThenByDescending(row => row.Stats.Evaluated).FirstOrDefault(),
            rows.Where(row => row.Stats.MedianAgentTime is not null).OrderBy(row => row.Stats.MedianAgentTime).FirstOrDefault(),
            rows.Where(row => row.Stats.MedianTokens is not null).OrderBy(row => row.Stats.MedianTokens).FirstOrDefault());
    }

    public static string CompactTokens(decimal value) => value >= 1000
        ? FormattableString.Invariant($"{value / 1000:0.#}k") : FormattableString.Invariant($"{value:0.#}");

    private static decimal? Median(IEnumerable<long?> values)
    {
        var measured = values.OfType<long>().Where(value => value >= 0).Order().ToArray();
        return measured.Length == 0 ? null
            : measured[(measured.Length - 1) / 2] + (measured[measured.Length / 2] - measured[(measured.Length - 1) / 2]) / 2m;
    }
}

public sealed record RunGroupStats(int Passed, int Evaluated, TimeSpan? MedianAgentTime, decimal? MedianTokens);

public sealed record ConfigurationStats(string ConfigurationId, RunGroupStats Stats);

public sealed record DashboardHeadlines(ConfigurationStats? MostCorrect, ConfigurationStats? Fastest, ConfigurationStats? Leanest);
