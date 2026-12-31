using System.Collections.Immutable;
using System.IO.Compression;
using System.Text.Json;
using Xunit;

namespace ComparisonCore.Tests;

public sealed class RunEvidenceExportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("run-evidence-").FullName;

    [Fact]
    public void EmptyHistoryCannotExportAndAnUnstartedComparisonExportsNoInventedRuns()
    {
        using var workflow = Open();
        string destination = Path.Combine(_root, "results.zip");

        Assert.Throws<KeyNotFoundException>(() => workflow.ExportRunEvidence(Guid.NewGuid(), destination, []));
        Assert.False(File.Exists(destination));

        var comparison = Create(workflow, 3);
        workflow.ExportRunEvidence(comparison.Id, destination, []);

        using var archive = ZipFile.OpenRead(destination);
        using var json = ReadResults(archive);
        Assert.Equal(comparison.Id, json.RootElement.GetProperty("comparison").GetProperty("id").GetGuid());
        Assert.Equal(3, json.RootElement.GetProperty("plannedRunCount").GetInt32());
        Assert.Empty(json.RootElement.GetProperty("runs").EnumerateArray());
    }

    [Fact]
    public async Task ReopenedRunExportsEvidenceWithoutCredentialsOrProtectedInputs()
    {
        const string secret = "sample-token+quoted\"";
        const string patch = "diff --git a/file b/file\n+" + secret + "\n";
        var executor = new Executor(new(RunOutcome.Finished, new(InputTokens: 0),
            new(patch, "response " + secret), Diagnostic: secret));
        Guid comparisonId;
        using (var workflow = Open(executor))
        {
            var comparison = Create(workflow, task: new(" =\"task\"", "commit", "prompt " + secret, "environment",
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), [new("check", "protected command", true)],
                RepositoryPath: "local-only-path", PreparedState: "local-only-state"));
            comparisonId = comparison.Id;
            await workflow.ExecuteAsync(comparisonId, 1);
        }

        using var reopened = Open();
        string destination = Path.Combine(_root, "saved.zip");
        reopened.ExportRunEvidence(comparisonId, destination, [secret]);
        using var archive = ZipFile.OpenRead(destination);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            string content = reader.ReadToEnd();
            Assert.DoesNotContain("sample-token", content);
            Assert.DoesNotContain("protected command", content);
            Assert.DoesNotContain("local-only", content);
        }

        using var json = ReadResults(archive);
        var snapshot = json.RootElement.GetProperty("comparison");
        Assert.Equal("environment", snapshot.GetProperty("tasks")[0].GetProperty("preparedEnvironment").GetString());
        Assert.Equal("model", snapshot.GetProperty("configurations")[0].GetProperty("strategy").GetProperty("modelId").GetString());
        var row = Assert.Single(json.RootElement.GetProperty("runs").EnumerateArray());
        var run = row.GetProperty("run");
        Assert.Equal("Finished", run.GetProperty("outcome").GetString());
        Assert.Equal(" =\"task\"", run.GetProperty("taskId").GetString());
        Assert.Equal("Passed", run.GetProperty("evaluation").GetProperty("commands")[0].GetProperty("outcome").GetString());
        Assert.Equal(0, run.GetProperty("usage").GetProperty("inputTokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("usage").GetProperty("outputTokens").ValueKind);
        Assert.Equal("Partial", row.GetProperty("usageCompleteness").GetString());
        Assert.True(row.GetProperty("patchRedacted").GetBoolean());
        Assert.Contains(row.GetProperty("events").EnumerateArray(), item => item.GetProperty("kind").GetString() == "Evaluating");
        Assert.Equal("diff --git a/file b/file\n+[REDACTED]\n", ReadEntry(archive, row.GetProperty("patch").GetString()!));
        Assert.Equal("response [REDACTED]", ReadEntry(archive, row.GetProperty("transcript").GetString()!));
        string csv = ReadEntry(archive, "results.csv");
        Assert.Contains(",Partial,0,", csv);
        Assert.Contains(",\"' =\"\"task\"\"\",", csv);
        Assert.Contains("sensitive", json.RootElement.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task InUseComparisonDoesNotPublishAnExport()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var workflow = new ComparisonWorkflow(Path.Combine(_root, "history"),
            new BlockingExecutor(started, release), new Evaluator());
        var comparison = Create(workflow);
        string destination = Path.Combine(_root, "active.zip");
        Task execution = workflow.ExecuteAsync(comparison.Id, 1);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Throws<InvalidOperationException>(() => workflow.ExportRunEvidence(comparison.Id, destination, []));
            Assert.False(File.Exists(destination));
        }
        finally
        {
            release.TrySetResult();
            await execution;
        }
    }

    [Fact]
    public async Task CancellationWhileWritingLeavesNoPublishedOrTemporaryFile()
    {
        using var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("patch"))));
        var comparison = Create(workflow, 2);
        await workflow.ExecuteAsync(comparison.Id, 2);
        string destination = Path.Combine(_root, "cancelled.zip");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(completed =>
        {
            Assert.Equal(1, completed);
            Assert.Single(Directory.GetFiles(_root, ".run-evidence-*.tmp"));
            cancellation.Cancel();
        });

        Assert.Throws<OperationCanceledException>(() =>
            workflow.ExportRunEvidence(comparison.Id, destination, [], cancellation.Token, progress));
        Assert.Empty(Directory.GetFiles(_root));
        Assert.Equal(2, workflow.GetRuns(comparison.Id).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingDestinationIsNeverReplaced(bool readOnly)
    {
        using var workflow = Open();
        var comparison = Create(workflow);
        string destination = Path.Combine(_root, "results.zip");
        File.WriteAllText(destination, "previous export");
        if (readOnly)
        {
            File.SetAttributes(destination, FileAttributes.ReadOnly);
        }
        try
        {
            Assert.ThrowsAny<IOException>(() => workflow.ExportRunEvidence(comparison.Id, destination, []));
            Assert.Equal("previous export", File.ReadAllText(destination));
            Assert.Equal(destination, Assert.Single(Directory.GetFiles(_root)));
        }
        finally
        {
            File.SetAttributes(destination, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task SimulatedDiskFullWhileWritingLeavesNoPublishedOrTemporaryFile()
    {
        using var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("patch"))));
        var comparison = Create(workflow);
        await workflow.ExecuteAsync(comparison.Id, 1);
        string destination = Path.Combine(_root, "unfinished.zip");
        var diskFull = new IOException("Simulated disk full", unchecked((int)0x80070070));
        var progress = new InlineProgress(_ => throw diskFull);

        Assert.Same(diskFull, Assert.Throws<IOException>(() =>
            workflow.ExportRunEvidence(comparison.Id, destination, [], runsWritten: progress)));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task LargeArtifactsWithDuplicateAndUnusableSourceNamesKeepUniqueSafeArchivePaths()
    {
        const string paths = "diff --git a/../../CON b/../../CON\n"
            + "diff --git \"a/\u96EA and spaces\" \"b/\u96EA and spaces\"\n";
        string patch = paths + new string('p', 1024 * 1024);
        string transcript = new string('t', 2 * 1024 * 1024);
        using var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new(patch, transcript))));
        var comparison = Create(workflow, 2);
        await workflow.ExecuteAsync(comparison.Id, 2);
        string destination = Path.Combine(_root, "\u96EA results.zip");
        workflow.ExportRunEvidence(comparison.Id, destination, []);

        using var archive = ZipFile.OpenRead(destination);
        string[] names = [.. archive.Entries.Select(entry => entry.FullName)];
        Assert.Equal(6, names.Length);
        Assert.Equal(6, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var run in workflow.GetRuns(comparison.Id))
        {
            Assert.Equal(patch, ReadEntry(archive, $"runs/{run.Id:N}/change.patch"));
            Assert.Equal(transcript, ReadEntry(archive, $"runs/{run.Id:N}/transcript.txt"));
        }
    }

    [Fact]
    public async Task InterruptedAndNotStartedSlotsRemainDistinctAtMaximumSchedule()
    {
        var executor = new Executor(new(RunOutcome.Finished, Cleanup: CleanupStatus.Unverified));
        Guid comparisonId;
        using (var workflow = Open(executor))
        {
            var comparison = Create(workflow, ComparisonWorkflow.MaxPlannedRuns);
            comparisonId = comparison.Id;
            await workflow.ExecuteAsync(comparisonId, comparison.PlannedRunCount);
            MarkInterrupted(workflow.GetRuns(comparisonId)[0].Id);
        }

        using var reopened = Open();
        string destination = Path.Combine(_root, "full.zip");
        reopened.ExportRunEvidence(comparisonId, destination, []);
        using var archive = ZipFile.OpenRead(destination);
        using var json = ReadResults(archive);
        var rows = json.RootElement.GetProperty("runs");
        Assert.Equal(1000, rows.GetArrayLength());
        Assert.Equal("Interrupted", rows[0].GetProperty("run").GetProperty("outcome").GetString());
        Assert.Equal("Unavailable", rows[0].GetProperty("usageCompleteness").GetString());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("patch").ValueKind);
        Assert.Contains(rows[0].GetProperty("events").EnumerateArray(), item => item.GetProperty("kind").GetString() == "Started");
        Assert.Empty(rows[999].GetProperty("events").EnumerateArray());
        Assert.Contains("Not started", rows[999].GetProperty("run").GetProperty("diagnostic").GetString());
        Assert.Equal(1001, ReadEntry(archive, "results.csv").Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
    }

    private void MarkInterrupted(Guid runId)
    {
        // Set up the database left behind if the app stops before saving the terminal outcome.
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(_root, "history", "history.sqlite")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE runs SET payload = json_set(payload, '$.Outcome', $outcome) WHERE id = $id";
        command.Parameters.AddWithValue("$outcome", (int)RunOutcome.InProgress);
        command.Parameters.AddWithValue("$id", runId.ToString("N"));
        Assert.Equal(1, command.ExecuteNonQuery());

        // A torn final event must not hide earlier valid events or fail the export.
        string events = Path.Combine(_root, "history", "artifacts", runId.ToString("N"), "events.jsonl");
        File.AppendAllText(events, "{");
    }

    private ComparisonWorkflow Open(Executor? executor = null) =>
        new(Path.Combine(_root, "history"), executor ?? new(), new Evaluator());

    private static Comparison Create(ComparisonWorkflow workflow, int repetitions = 1, TaskDefinition? task = null) =>
        workflow.CreateComparison([task ?? new("task", "commit", "prompt", "environment",
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), ImmutableArray<AcceptanceCheck>.Empty)],
            [new("configuration", new(ModelStrategyKind.Fixed, "model"), [], [], [])], repetitions);

    private static JsonDocument ReadResults(ZipArchive archive)
    {
        using var stream = archive.GetEntry("results.json")!.Open();
        return JsonDocument.Parse(stream);
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        using var reader = new StreamReader(archive.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private sealed class Executor(ExecutionResult? result = null) : IRunExecutor
    {
        public Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(result ?? new ExecutionResult(RunOutcome.Finished));
    }

    private sealed class BlockingExecutor(TaskCompletionSource started, TaskCompletionSource release) : IRunExecutor
    {
        public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
        {
            started.SetResult();
            await release.Task.WaitAsync(cancellationToken);
            return new(RunOutcome.Finished);
        }
    }

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private sealed class Evaluator : IRunEvaluator
    {
        public Task<IReadOnlyList<CommandReport>> EvaluateAsync(EvaluationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CommandReport>>([new("check", 0)]);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
