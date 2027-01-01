using ComparisonCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CompareModels.WinUI;

/// <summary>A row of the Comparison history list.</summary>
public sealed class HistoryRow(Comparison comparison)
{
    public Comparison Comparison { get; } = comparison;

    public string Title => Comparison.Tasks.IsDefaultOrEmpty ? "Comparison" : Snippet(Comparison.Tasks[0].Prompt);

    public string Subtitle => $"{string.Join(" vs ", Comparison.Configurations.Select(config => config.Id))}";

    public string Detail => $"{Plural(Comparison.Tasks.Length, "Task")} × {Plural(Comparison.Repetitions, "repetition")} · "
        + Plural(Comparison.PlannedRunCount, "Run");

    // Screen readers announce the row through ToString.
    public override string ToString() => $"{Title}. {Subtitle}. {Detail}";

    internal static string Snippet(string text)
    {
        string line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 60 ? line : line[..60].TrimEnd() + "…";
    }

    internal static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
}

/// <summary>One line of an untrusted patch preview; only its leading character selects the style.</summary>
public sealed class DiffLine(string text, PatchLineKind kind)
{
    public string Text { get; } = text;
    public PatchLineKind Kind { get; } = kind;

    // Screen readers announce each line through ToString.
    public override string ToString() => Kind switch
    {
        PatchLineKind.Added => $"Added: {Text}",
        PatchLineKind.Removed => $"Removed: {Text}",
        _ => Text.Length == 0 ? "Blank line" : Text
    };

    internal static List<DiffLine> Parse(string patch, string? agentResponse) =>
        [.. ComparisonDashboard.ClassifyPatch(patch, agentResponse).Select(line => new DiffLine(line.Text, line.Kind))];
}

public sealed partial class DiffLineTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Plain { get; set; }
    public DataTemplate? Added { get; set; }
    public DataTemplate? Removed { get; set; }
    public DataTemplate? Hunk { get; set; }
    public DataTemplate? File { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => (item as DiffLine)?.Kind switch
    {
        PatchLineKind.Added => Added,
        PatchLineKind.Removed => Removed,
        PatchLineKind.Hunk => Hunk,
        PatchLineKind.File => File,
        _ => Plain
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
