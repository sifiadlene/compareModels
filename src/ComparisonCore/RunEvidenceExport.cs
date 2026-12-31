using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ComparisonCore;

public static class RunEvidenceExport
{
    public const string SensitivityWarning = "Prompts, code, diffs, and execution output may still contain sensitive data. "
        + "A redacted patch differs from the original and may not apply.";

    internal static bool Write(ComparisonWorkflow workflow, Guid comparisonId, string destination,
        IEnumerable<string> knownSecrets, Func<string, bool> containsCredential, CancellationToken cancellationToken,
        IProgress<int>? runsWritten)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var comparison = workflow.GetComparison(comparisonId);
        var runs = workflow.GetRuns(comparisonId);
        string target = Path.GetFullPath(destination);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".run-evidence-{Guid.NewGuid():N}.tmp");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        var redactor = new SecretRedactor(knownSecrets, containsCredential);
        options.Converters.Add(redactor);

        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bool published = false;
        bool patchesChanged = false;
        try
        {
            using (file)
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var artifacts = new List<ArtifactEntries>(runs.Length);
                foreach (var run in runs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var evidence = workflow.GetArtifacts(run.Id);
                    string? patch = WriteArtifact(archive, run.Id, "change.patch", evidence.CodePatch, redactor, out bool changed);
                    patchesChanged |= changed;
                    string? transcript = WriteArtifact(archive, run.Id, "transcript.txt", evidence.Transcript, redactor, out _);
                    artifacts.Add(new(patch, transcript, changed));
                }

                using (var stream = archive.CreateEntry("results.json").Open())
                using (var json = new Utf8JsonWriter(stream))
                {
                    json.WriteStartObject();
                    json.WriteNumber("schemaVersion", 1);
                    json.WriteString("warning", SensitivityWarning);
                    json.WriteNumber("plannedRunCount", comparison.PlannedRunCount);
                    json.WritePropertyName("comparison");
                    JsonSerializer.Serialize(json, new
                    {
                        comparison.Id,
                        comparison.Repetitions,
                        comparison.Configurations,
                        Tasks = comparison.Tasks.Select(task => new
                        {
                            task.Id, task.StartingCommit, task.Prompt, task.PreparedEnvironment, task.AgentEnvironment,
                            task.BaselineIdentity, task.RunTimeout, task.EvaluationTimeout,
                            Checks = task.Checks.Select(check => new { check.Id, check.Withheld })
                        })
                    }, options);
                    json.WriteStartArray("runs");
                    for (int i = 0; i < runs.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Run run = runs[i];
                        var entries = artifacts[i];
                        json.WriteStartObject();
                        json.WritePropertyName("run");
                        JsonSerializer.Serialize(json, run, options);
                        json.WriteString("usageCompleteness", UsageOf(run).ToString());
                        json.WriteString("correctness", (run.Evaluation?.Correctness ?? Correctness.Unavailable).ToString());
                        json.WritePropertyName("events");
                        JsonSerializer.Serialize(json, workflow.GetEvents(run.Id), options);
                        json.WriteString("patch", entries.Patch);
                        json.WriteString("transcript", entries.Transcript);
                        json.WriteBoolean("patchRedacted", entries.PatchRedacted);
                        json.WriteEndObject();
                        json.Flush();
                        runsWritten?.Report(i + 1);
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }

                using var csv = new StreamWriter(archive.CreateEntry("results.csv").Open()) { NewLine = "\r\n" };
                csv.WriteLine("runId,sequence,repetition,taskId,configurationId,outcome,usageCompleteness,inputTokens,"
                    + "outputTokens,cacheReadTokens,cacheWriteTokens,reasoningTokens,correctness");
                foreach (var run in runs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    csv.WriteLine(string.Join(',', run.Id.ToString("D"), Number(run.Sequence), Number(run.Repetition),
                        CsvCell(redactor.Apply(run.TaskId)), CsvCell(redactor.Apply(run.ConfigurationId)),
                        run.Outcome.ToString(), UsageOf(run).ToString(), Number(run.Usage?.InputTokens),
                        Number(run.Usage?.OutputTokens), Number(run.Usage?.CacheReadTokens), Number(run.Usage?.CacheWriteTokens),
                        Number(run.Usage?.ReasoningTokens), (run.Evaluation?.Correctness ?? Correctness.Unavailable).ToString()));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target);
            published = true;
            return patchesChanged;
        }
        finally
        {
            if (!published)
            {
                File.Delete(temporary);
            }
        }
    }

    private static string? WriteArtifact(ZipArchive archive, Guid runId, string fileName, string? content,
        SecretRedactor redactor, out bool redacted)
    {
        redacted = false;
        if (content is null)
        {
            return null;
        }
        string safe = redactor.Apply(content);
        redacted = safe != content;
        string name = $"runs/{runId:N}/{fileName}";
        using var output = new StreamWriter(archive.CreateEntry(name).Open());
        output.Write(safe);
        return name;
    }

    private static UsageCompleteness UsageOf(Run run) => run.Usage?.Completeness ?? UsageCompleteness.Unavailable;

    private static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static string CsvCell(string value)
    {
        if (value.AsSpan().TrimStart() is ['=' or '+' or '-' or '@', ..] || value is ['\t' or '\r' or '\n', ..])
        {
            value = "'" + value;
        }
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private sealed record ArtifactEntries(string? Patch, string? Transcript, bool PatchRedacted);

    private sealed class SecretRedactor(IEnumerable<string> knownSecrets, Func<string, bool> containsCredential) : JsonConverter<string>
    {
        private readonly string[] _secrets = knownSecrets.Where(secret => !string.IsNullOrEmpty(secret))
            .Distinct(StringComparer.Ordinal).OrderByDescending(secret => secret.Length).ToArray();

        public string Apply(string value)
        {
            foreach (string secret in _secrets)
            {
                value = value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            }
            return containsCredential(value) ? "[REDACTED]" : value;
        }

        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Export is write-only.");

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Apply(value));
    }
}
