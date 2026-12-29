using System.Globalization;
using System.Text;

namespace IsolatedCopilotRun;

internal static class ComparisonPatch
{
    private const int MaxPatchChars = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async Task<string> CreateAsync(ComparisonSnapshot baseline, ComparisonSnapshot candidate, CancellationToken token)
    {
        var paths = baseline.Files.Keys.Union(candidate.Files.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var hunks = await ReadContextAsync(paths, baseline, candidate, token);
        var patch = new StringBuilder();
        for (int index = 0; index < paths.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            string path = paths[index];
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
                patch.Append($"--- {(before is null ? "/dev/null" : "a/" + path)}\n");
                patch.Append($"+++ {(after is null ? "/dev/null" : "b/" + path)}\n");
                if (before is not null && after is not null)
                {
                    patch.Append(hunks[index]);
                }
                else
                {
                    string oldText = Text(before);
                    string newText = Text(after);
                    int oldLines = CountLines(oldText);
                    int newLines = CountLines(newText);
                    patch.Append($"@@ -{(oldLines == 0 ? 0 : 1)},{oldLines} +{(newLines == 0 ? 0 : 1)},{newLines} @@\n");
                    AppendLines(patch, oldText, '-');
                    AppendLines(patch, newText, '+');
                }
            }
            CheckSize(patch);
        }
        var result = patch.ToString();
        if (StrictUtf8.GetByteCount(result) > MaxPatchChars)
        {
            throw new InvalidDataException("The code diff exceeds the retained diff limit.");
        }
        return result;
    }

    private static async Task<Dictionary<int, string>> ReadContextAsync(string[] paths, ComparisonSnapshot baseline,
        ComparisonSnapshot candidate, CancellationToken token)
    {
        string? scratch = null;
        var expected = new Queue<int>();
        try
        {
            for (int index = 0; index < paths.Length; index++)
            {
                var path = paths[index];
                if (!baseline.Files.TryGetValue(path, out var before) || !candidate.Files.TryGetValue(path, out var after)
                    || before.Content.AsSpan().SequenceEqual(after.Content))
                {
                    continue;
                }
                ValidateText(before);
                ValidateText(after);
                if (scratch is null)
                {
                    scratch = Directory.CreateTempSubdirectory("comparison-diff-").FullName;
                    Directory.CreateDirectory(Path.Combine(scratch, "before"));
                    Directory.CreateDirectory(Path.Combine(scratch, "after"));
                }
                string name = index.ToString("D4", CultureInfo.InvariantCulture);
                await File.WriteAllBytesAsync(Path.Combine(scratch, "before", name), before.Content, token);
                await File.WriteAllBytesAsync(Path.Combine(scratch, "after", name), after.Content, token);
                expected.Enqueue(index);
            }
            var result = new Dictionary<int, string>();
            if (scratch is null)
            {
                return result;
            }
            string output = StrictUtf8.GetString(await ComparisonGitSource.DiffAsync(scratch,
                MaxPatchChars + ComparisonSnapshot.MaxFiles * 160, token));
            foreach (string section in output.TrimEnd('\n').Split("\ndiff --git ", StringSplitOptions.None))
            {
                string body = section.StartsWith("diff --git ", StringComparison.Ordinal) ? section[11..] : section;
                if (!expected.TryDequeue(out int index))
                {
                    throw new InvalidDataException("Git returned an unexpected file in the retained diff.");
                }
                string name = index.ToString("D4", CultureInfo.InvariantCulture);
                int hunk = body.IndexOf("\n@@ ", StringComparison.Ordinal);
                if (hunk < 0 || !body.StartsWith($"before/{name} after/{name}\n", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Git did not return contextual hunks for the changed file.");
                }
                result.Add(index, body[(hunk + 1)..] + "\n");
            }
            if (expected.Count != 0)
            {
                throw new InvalidDataException("Git did not return every changed file.");
            }
            return result;
        }
        finally
        {
            if (scratch is not null)
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    private static string Mode(SnapshotFile file) => file.Executable ? "100755" : "100644";

    private static string Text(SnapshotFile? file)
    {
        if (file is null)
        {
            return "";
        }
        if (file.Content.Length > MaxPatchChars)
        {
            throw new InvalidDataException("A changed file exceeds the retained diff limit.");
        }
        ValidateText(file);
        return StrictUtf8.GetString(file.Content);
    }

    private static void ValidateText(SnapshotFile file)
    {
        if (Array.IndexOf(file.Content, (byte)0) >= 0)
        {
            throw new InvalidDataException("A changed file is binary.");
        }
        _ = StrictUtf8.GetCharCount(file.Content);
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
