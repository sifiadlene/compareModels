using System.Text;

namespace ComparisonCore;

public static class RunTelemetryPresentation
{
    private const string Unavailable = "Not available";

    public const string InvoiceWarning = "Cancellation and time limits do not guarantee a hard invoice cap.";

    public static string Describe(Run run)
    {
        var text = new StringBuilder($"Agent elapsed: {Duration(run.Timing?.AgentElapsed)}" +
            $"\nAPI duration (reported calls only): {Duration(run.Timing?.ApiDuration)}" +
            $"\nFirst-token latency (one reported call): {Duration(run.Timing?.FirstTokenLatency)}" +
            $"\nEvaluation duration: {Duration(run.Timing?.EvaluationElapsed)}");
        if (run.Usage is { } usage)
        {
            text.Append($"\nToken usage ({usage.Completeness}): ")
                .Append(Tokens(usage.InputTokens, usage.OutputTokens, usage.ReasoningTokens, usage.CacheReadTokens, usage.CacheWriteTokens));
            if (usage.Attribution is { IsDefaultOrEmpty: false } entries)
            {
                foreach (var entry in entries)
                {
                    string model = string.IsNullOrWhiteSpace(entry.ModelId) ? "not reported" : entry.ModelId;
                    string agent = string.IsNullOrWhiteSpace(entry.AgentId) ? "not reported" : entry.AgentId;
                    text.Append($"\nModel {model} (agent {agent}): ")
                        .Append(Tokens(entry.InputTokens, entry.OutputTokens, entry.ReasoningTokens, entry.CacheReadTokens, entry.CacheWriteTokens));
                }
            }
        }
        else
        {
            text.Append($"\nToken usage: {Unavailable}");
        }
        if (run.RuntimeUsage is { } runtime)
        {
            string completeness = runtime.IsPartial switch { true => "partial", false => "complete", null => "completeness unknown" };
            text.Append(FormattableString.Invariant($"\nRuntime usage: {runtime.Quantity} {runtime.Unit} ({completeness})"));
        }
        else
        {
            text.Append($"\nRuntime usage: {Unavailable}");
        }
        return text.Append($"\nEstimated cost: {Unavailable} (no verified pricing conversion)").ToString();
    }

    public static string Duration(TimeSpan? duration)
    {
        if (duration is not { } elapsed)
        {
            return Unavailable;
        }
        var seconds = Math.Round(elapsed.TotalSeconds, 2);
        var minutes = Math.Truncate(seconds / 60);
        return minutes == 0 ? FormattableString.Invariant($"{seconds:0.##} s")
            : FormattableString.Invariant($"{minutes:0} min {seconds % 60:0.##} s");
    }

    private static string Tokens(long? input, long? output, long? reasoning, long? read, long? write) =>
        $"input {Count(input)}, output {Count(output)}, reasoning {Count(reasoning)}, cache read {Count(read)}, cache write {Count(write)}";

    private static string Count(long? count) => count is long value and >= 0 ? FormattableString.Invariant($"{value}") : Unavailable;
}
