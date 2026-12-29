using System.Text;

namespace IsolatedCopilotRun;

internal static class ComparisonPatch
{
    private const int MaxPatchChars = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string Create(ComparisonSnapshot baseline, ComparisonSnapshot candidate)
    {
        var patch = new StringBuilder();
        foreach (string path in baseline.Files.Keys.Union(candidate.Files.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            baseline.Files.TryGetValue(path, out var before);
            candidate.Files.TryGetValue(path, out var after);
            bool contentChanged = !(before?.Content ?? []).AsSpan().SequenceEqual(after?.Content ?? []);
            if (!contentChanged && before?.Executable == after?.Executable)
            {
                continue;
            }

            patch.Append($"diff --git a/{path} b/{path}\n");
            if (before is null)
            {
                patch.Append($"new file mode {Mode(after!)}\n");
            }
            else if (after is null)
            {
                patch.Append($"deleted file mode {Mode(before)}\n");
            }
            else if (before.Executable != after.Executable)
            {
                patch.Append($"old mode {Mode(before)}\nnew mode {Mode(after)}\n");
            }
            if (contentChanged)
            {
                string oldText = Text(before);
                string newText = Text(after);
                int oldLines = CountLines(oldText);
                int newLines = CountLines(newText);
                patch.Append($"--- {(before is null ? "/dev/null" : "a/" + path)}\n");
                patch.Append($"+++ {(after is null ? "/dev/null" : "b/" + path)}\n");
                patch.Append($"@@ -{(oldLines == 0 ? 0 : 1)},{oldLines} +{(newLines == 0 ? 0 : 1)},{newLines} @@\n");
                AppendLines(patch, oldText, '-');
                AppendLines(patch, newText, '+');
            }
            CheckSize(patch);
        }
        return patch.ToString();
    }

    private static string Mode(SnapshotFile file) => file.Executable ? "100755" : "100644";

    private static string Text(SnapshotFile? file)
    {
        if (file is null)
        {
            return "";
        }
        if (file.Content.Length > MaxPatchChars || Array.IndexOf(file.Content, (byte)0) >= 0)
        {
            throw new InvalidDataException("A changed file is binary or exceeds the retained diff limit.");
        }
        return StrictUtf8.GetString(file.Content);
    }

    private static int CountLines(string text) => text.Count(character => character == '\n')
        + (text.Length > 0 && text[^1] != '\n' ? 1 : 0);

    private static void AppendLines(StringBuilder patch, string text, char prefix)
    {
        foreach (var range in text.AsSpan().Split('\n'))
        {
            if (range.Start.Value == text.Length)
            {
                break;
            }
            patch.Append(prefix).Append(text.AsSpan()[range]).Append('\n');
            if (range.End.Value == text.Length)
            {
                patch.Append("\\ No newline at end of file\n");
            }
            CheckSize(patch);
        }
    }

    private static void CheckSize(StringBuilder patch)
    {
        if (patch.Length > MaxPatchChars)
        {
            throw new InvalidDataException("The code diff exceeds the retained diff limit.");
        }
    }
}
