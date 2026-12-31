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
    public void ExportKeepsTheExplicitAdvancedRequestsOfEachConfiguration()
    {
        using var workflow = Open();
        var comparison = workflow.CreateComparison([new("task", "commit", "prompt", "environment",
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), ImmutableArray<AcceptanceCheck>.Empty)],
            [new("plain", new(ModelStrategyKind.Fixed, "model"), [], [], []),
             new("explicit", new(ModelStrategyKind.Fixed, "model"), [], [], [],
                 Advanced: new([new(AdvancedSdkControl.Memory, false), new(AdvancedSdkControl.ToolSearch, false)]))], 1);
        string destination = Path.Combine(_root, "advanced.zip");
        workflow.ExportRunEvidence(comparison.Id, destination, []);

        using var archive = ZipFile.OpenRead(destination);
        using var json = ReadResults(archive);
        var configurations = json.RootElement.GetProperty("comparison").GetProperty("configurations");
        Assert.False(configurations[0].TryGetProperty("advanced", out _));
        var options = configurations[1].GetProperty("advanced").GetProperty("options");
        Assert.Equal([(nameof(AdvancedSdkControl.Memory), false), (nameof(AdvancedSdkControl.ToolSearch), false)],
            options.EnumerateArray().Select(option => (Control(option), option.GetProperty("enabled").GetBoolean())));

        static string Control(JsonElement option) => option.GetProperty("control") is { ValueKind: JsonValueKind.String } text
            ? text.GetString()! : ((AdvancedSdkControl)option.GetProperty("control").GetInt32()).ToString();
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
            Assert.Throws<InvalidOperationException>(() => workflow.DeleteComparison(comparison.Id));
            Assert.False(File.Exists(destination));
        }
        finally
        {
            release.TrySetResult();
            await execution;
        }
    }

    [Fact]
    public async Task DeletingOneComparisonRemovesOnlyItsOwnedEvidence()
    {
        string source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        using var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("patch", "transcript"))));
        var task = new TaskDefinition("task", "commit", "prompt", "environment",
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), [], RepositoryPath: source);
        var removed = Create(workflow, task: task);
        var kept = Create(workflow, task: task);
        await workflow.ExecuteAsync(removed.Id, 1);
        await workflow.ExecuteAsync(kept.Id, 1);
        Guid removedRun = Assert.Single(workflow.GetRuns(removed.Id)).Id;
        Guid keptRun = Assert.Single(workflow.GetRuns(kept.Id)).Id;
        string unrelated = Path.Combine(_root, "history", "artifacts", "unrelated");
        Directory.CreateDirectory(unrelated);

        workflow.DeleteComparison(removed.Id);

        Assert.Equal(kept.Id, Assert.Single(workflow.GetComparisons()).Id);
        Assert.Empty(workflow.GetRuns(removed.Id));
        Assert.False(Directory.Exists(Path.Combine(_root, "history", "artifacts", removedRun.ToString("N"))));
        Assert.Equal("patch", workflow.GetArtifacts(keptRun).CodePatch);
        Assert.True(Directory.Exists(unrelated));
        Assert.True(Directory.Exists(source));
    }

    [Fact]
    public async Task InterruptedArtifactDeletionRetriesOnRestartWithoutRestoringTheComparison()
    {
        var executor = new Executor(new(RunOutcome.Finished, Artifacts: new("patch")));
        Guid runId;
        Guid kept;
        using (var workflow = Open(executor))
        {
            var comparison = Create(workflow);
            kept = Create(workflow).Id;
            await workflow.ExecuteAsync(comparison.Id, 1);
            runId = Assert.Single(workflow.GetRuns(comparison.Id)).Id;
            executor.OnDelete = _ => throw new IOException("Simulated unavailable evidence location.");
            Assert.Throws<IOException>(() => workflow.DeleteComparison(comparison.Id));
            Assert.True(workflow.HasPendingArtifactDeletions);
        }
        using (var workflow = Open(executor))
        {
            Assert.True(workflow.HasPendingArtifactDeletions);
            Assert.Equal(kept, Assert.Single(workflow.GetComparisons()).Id);
        }
        var deleted = new List<Guid>();
        executor.OnDelete = deleted.Add;
        using var reopened = Open(executor);
        Assert.Equal(runId, Assert.Single(deleted));
        Assert.False(reopened.HasPendingArtifactDeletions);
        Assert.Equal(kept, Assert.Single(reopened.GetComparisons()).Id);
    }

    [Fact]
    public void ANewerDatabaseVersionIsRefusedWithoutChangingItsRows()
    {
        Guid id;
        using (var workflow = Open())
        {
            id = Create(workflow).Id;
        }
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version = 999";
        command.ExecuteNonQuery();
        Assert.Throws<NotSupportedException>(() => Open());
        command.CommandText = "PRAGMA user_version";
        Assert.Equal(999L, command.ExecuteScalar());
        command.CommandText = "SELECT id FROM comparisons";
        Assert.Equal(id.ToString("N"), command.ExecuteScalar());
    }

    [Fact]
    public void VersionOneQuarantineMigratesWithoutDiscardingExistingRows()
    {
        using (var workflow = Open())
        {
            Create(workflow);
        }
        UpdateHistory("""
            ALTER TABLE quarantined_history DROP COLUMN sequence;
            INSERT INTO quarantined_history VALUES ('runs', 'previous-record', NULL, '{');
            PRAGMA user_version = 1;
            """);
        using var reopened = Open();
        Assert.Single(reopened.GetComparisons());
        Assert.Equal(1, reopened.QuarantinedHistoryRows);
    }

    [Fact]
    public async Task InaccessibleArtifactLocationDoesNotDropPendingDeletion()
    {
        using var workflow = Open();
        var comparison = Create(workflow);
        await workflow.ExecuteAsync(comparison.Id, 1);
        string artifacts = Path.Combine(_root, "history", "artifacts");
        string moved = artifacts + "-saved";
        Directory.Move(artifacts, moved);
        File.WriteAllText(artifacts, "not a directory");

        Assert.Throws<IOException>(() => workflow.DeleteComparison(comparison.Id));
        Assert.True(workflow.HasPendingArtifactDeletions);
        Assert.Equal("not a directory", File.ReadAllText(artifacts));
    }

    [Fact]
    public async Task CorruptPatchIsUnavailableWithoutHidingOtherEvidence()
    {
        const string secret = "runtime-only-credential";
        Guid comparisonId;
        string runDirectory;
        using (var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("patch", "response " + secret)))))
        {
            comparisonId = Create(workflow).Id;
            await workflow.ExecuteAsync(comparisonId, 1);
            Guid runId = Assert.Single(workflow.GetRuns(comparisonId)).Id;
            runDirectory = Path.Combine(_root, "history", "artifacts", runId.ToString("N"));
        }
        File.WriteAllBytes(Path.Combine(runDirectory, "change.patch"), [0xFF, 0xFF]);

        using var reopened = Open(preflight: new CredentialPreflight(secret));
        string destination = Path.Combine(_root, "results.zip");
        Assert.False(reopened.ExportRunEvidence(comparisonId, destination, []));
        using var archive = ZipFile.OpenRead(destination);
        using var json = ReadResults(archive);
        var row = Assert.Single(json.RootElement.GetProperty("runs").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("patch").ValueKind);
        Assert.Equal("[REDACTED]", ReadEntry(archive, row.GetProperty("transcript").GetString()!));
    }

    [Fact]
    public async Task CorruptRowsAreQuarantinedWithoutLosingUnrelatedHistory()
    {
        Guid valid;
        Guid validRun;
        Guid invalid;
        Guid invalidDraft;
        using (var workflow = Open())
        {
            invalid = Create(workflow).Id;
            invalidDraft = Create(workflow).Id;
            valid = Create(workflow).Id;
            await workflow.ExecuteAsync(invalid, 1);
            await workflow.ExecuteAsync(valid, 1);
            validRun = Assert.Single(workflow.GetRuns(valid)).Id;
        }
        using (var connection = Connect())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                    UPDATE comparisons SET payload = 'null' WHERE id = $invalid;
                    UPDATE comparisons SET payload = '{' WHERE id = $draft;
                    UPDATE runs SET payload = json_set(payload, '$.Outcome', 999) WHERE comparison = $valid;
                    """;
            command.Parameters.AddWithValue("$invalid", invalid.ToString("N"));
            command.Parameters.AddWithValue("$draft", invalidDraft.ToString("N"));
            command.Parameters.AddWithValue("$valid", valid.ToString("N"));
            Assert.Equal(3, command.ExecuteNonQuery());
        }

        for (int reopen = 0; reopen < 2; reopen++)
        {
            using var workflow = Open();
            Assert.Equal(valid, Assert.Single(workflow.GetComparisons()).Id);
            var recovered = Assert.Single(workflow.GetRuns(valid));
            Assert.Equal(RunOutcome.Interrupted, recovered.Outcome);
            Assert.Equal(validRun, recovered.Id);
            Assert.Contains("unreadable", recovered.Diagnostic);
            Assert.Equal(4, workflow.QuarantinedHistoryRows);
        }
    }

    [Theory]
    [InlineData("json_set(payload, '$.Sequence', 500)")]
    [InlineData("json_set(payload, '$.Evaluation', json('{}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":null}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[null]}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[{}]}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[{\"Tests\":null}]}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[{\"Tests\":[null]}]}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[{\"Outcome\":999,\"Tests\":[]}]}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[{\"Tests\":[{\"Outcome\":999}]}]}'))")]
    [InlineData("json_set(payload, '$.Usage', json('{\"Attribution\":[null]}'))")]
    [InlineData("json_set(payload, '$.Models', json('{}'))")]
    [InlineData("json_set(payload, '$.Models', json('{\"ModelIds\":[\" \"]}'))")]
    [InlineData("json_remove(payload, '$.TaskId')")]
    [InlineData("json_set(payload, '$.TaskId', ' ')")]
    [InlineData("json_set(payload, '$.ConfigurationId', NULL)")]
    [InlineData("json_set(payload, '$.ConfigurationId', '')")]
    [InlineData("json_set(payload, '$.RequestedStrategy', json('{\"Kind\":0}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[{\"CheckId\":null,\"Tests\":[]}]}'))")]
    [InlineData("json_set(payload, '$.Evaluation', json('{\"Commands\":[{\"CheckId\":\"check\",\"Tests\":[{\"Name\":\" \"}]}]}'))")]
    public async Task UnreadableRunKeepsItsOriginalSlotAndOwnedEvidence(string expression)
    {
        Guid comparisonId;
        Guid runId;
        using (var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("kept patch")))))
        {
            comparisonId = Create(workflow).Id;
            await workflow.ExecuteAsync(comparisonId, 1);
            runId = Assert.Single(workflow.GetRuns(comparisonId)).Id;
        }
        UpdateHistory($"UPDATE runs SET payload = {expression}");
        using var reopened = Open();
        var run = Assert.Single(reopened.GetRuns(comparisonId));
        Assert.Equal((runId, 0), (run.Id, run.Sequence));
        Assert.Contains("unreadable", run.Diagnostic);
        Assert.Equal("kept patch", reopened.GetArtifacts(runId).CodePatch);
    }

    [Fact]
    public async Task OutOfRangeStoredSlotDoesNotHideTheScheduledSlot()
    {
        Guid comparisonId;
        using (var workflow = Open())
        {
            comparisonId = Create(workflow).Id;
            await workflow.ExecuteAsync(comparisonId, 1);
        }
        UpdateHistory("UPDATE runs SET sequence = 500, payload = json_set(payload, '$.Sequence', 500)");
        using var reopened = Open();
        Assert.Equal(0, Assert.Single(reopened.GetRuns(comparisonId)).Sequence);
        Assert.Equal(1, reopened.QuarantinedHistoryRows);
    }

    [Theory]
    [InlineData("$.Configurations[0].Tools")]
    [InlineData("$.Configurations[0].Permissions")]
    [InlineData("$.Configurations[0].InitialContext")]
    public void MissingConfigurationArraysAreQuarantined(string missingPath)
    {
        using (var workflow = Open())
        {
            Create(workflow);
        }
        UpdateHistory($"UPDATE comparisons SET payload = json_remove(payload, '{missingPath}')");
        using var reopened = Open();
        Assert.Empty(reopened.GetComparisons());
        Assert.Equal(1, reopened.QuarantinedHistoryRows);
    }

    [Theory]
    [InlineData("$.Tasks[0].Id", null)]
    [InlineData("$.Tasks[0].Id", " ")]
    [InlineData("$.Tasks[0].StartingCommit", null)]
    [InlineData("$.Tasks[0].PreparedEnvironment", "")]
    [InlineData("$.Tasks[0].Prompt", null)]
    [InlineData("$.Tasks[0].Checks[0].Id", " ")]
    [InlineData("$.Tasks[0].Checks[0].Command", null)]
    [InlineData("$.Configurations[0].Id", null)]
    [InlineData("$.Configurations[0].Id", "")]
    [InlineData("$.Configurations[0].Strategy.ModelId", " ")]
    [InlineData("$.Configurations[0].McpServers[0].Name", null)]
    public async Task MissingComparisonIdentifiersAreQuarantined(string path, string? value)
    {
        using (var workflow = Open())
        {
            var comparison = workflow.CreateComparison([new("task", "commit", "prompt", "environment",
                    TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), [new("check", "command")])],
                [new("configuration", new(ModelStrategyKind.Fixed, "model"), [], [], [],
                    McpServers: [new("server", ["run"], ["tool"])])], 1);
            await workflow.ExecuteAsync(comparison.Id, 1);
        }
        using (var connection = Connect())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE comparisons SET payload = json_set(payload, $path, $value)";
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        using var reopened = Open();
        Assert.Empty(reopened.GetComparisons());
        Assert.Equal(2, reopened.QuarantinedHistoryRows);
    }

    [Theory]
    [InlineData("tasks", null, null)]
    [InlineData("tasks", "$.Draft.RepositoryPath", null)]
    [InlineData("tasks", "$.Draft.Commit", null)]
    [InlineData("tasks", "$.Draft.Prompt", null)]
    [InlineData("tasks", "$.Draft.Packages", null)]
    [InlineData("tasks", "$.Draft.SetupCommand", null)]
    [InlineData("tasks", "$.Draft.AcceptanceCommand", null)]
    [InlineData("configurations", null, null)]
    [InlineData("configurations", "$.Draft.Name", null)]
    [InlineData("configurations", "$.Draft.Name", " ")]
    [InlineData("configurations", "$.Draft.Strategy.ModelId", "")]
    [InlineData("configurations", "$.Draft.McpServers", "[{\"Name\":\" \",\"Command\":[\"run\"],\"AllowedTools\":[]}]")]
    public void SavedRecordsWithoutRequiredTextAreQuarantined(string table, string? path, string? value)
    {
        using (Open())
        {
        }
        string id = Guid.NewGuid().ToString("N");
        string payload = table == "tasks"
            ? $$$"""{"Id":"{{{Guid.ParseExact(id, "N")}}}","Draft":{"RepositoryPath":"repository","Commit":"commit","Prompt":"prompt","Packages":"","SetupCommand":"","AcceptanceCommand":"check","AcceptanceArguments":[],"Limits":{"RunTimeout":"00:10:00"}},"Preparation":{"Status":0},"PreparedAt":"2026-01-01T00:00:00+00:00"}"""
            : $$$"""{"Id":"{{{Guid.ParseExact(id, "N")}}}","Draft":{"Name":"configuration","Strategy":{"Kind":0,"ModelId":"model"}},"SavedAt":"2026-01-01T00:00:00+00:00"}""";
        using (var connection = Connect())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = path is null
                ? $"INSERT INTO {table} VALUES ($id, $payload)"
                : $"INSERT INTO {table} VALUES ($id, json_set($payload, $path, {(value?.StartsWith('[') == true ? "json($value)" : "$value")}))";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$payload", payload);
            command.Parameters.AddWithValue("$path", (object?)path ?? DBNull.Value);
            command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        using var reopened = Open();
        int kept = table == "tasks" ? reopened.GetSavedTasks().Length : reopened.GetSavedConfigurations().Length;
        Assert.Equal(path is null ? (1, 0) : (0, 1), (kept, reopened.QuarantinedHistoryRows));
    }

    [Fact]
    public async Task ExportKeepsOtherRunsWhenOneRetainedRunHasNoIdentifiers()
    {
        Guid comparisonId;
        Guid damaged;
        using (var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("patch")))))
        {
            comparisonId = Create(workflow, 2).Id;
            await workflow.ExecuteAsync(comparisonId, 2);
            damaged = workflow.GetRuns(comparisonId)[1].Id;
        }
        UpdateHistory($"UPDATE runs SET payload = json_remove(payload, '$.TaskId', '$.ConfigurationId') WHERE id = '{damaged:N}'");
        using var reopened = Open();
        string destination = Path.Combine(_root, "partial.zip");
        reopened.ExportRunEvidence(comparisonId, destination, []);
        using var archive = ZipFile.OpenRead(destination);
        using var json = ReadResults(archive);
        var rows = json.RootElement.GetProperty("runs").EnumerateArray().Select(row => row.GetProperty("run")).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(["Finished", "Interrupted"], rows.Select(row => row.GetProperty("outcome").GetString()));
        Assert.All(rows, row => Assert.Equal("task", row.GetProperty("taskId").GetString()));
        Assert.Contains("unreadable", rows[1].GetProperty("diagnostic").GetString());
    }

    [Theory]
    [InlineData("json_set(payload, '$.TaskId', 'other')", false)]
    [InlineData("json_set(payload, '$.ConfigurationId', 'other')", false)]
    [InlineData("json_set(payload, '$.Repetition', 1)", false)]
    [InlineData("json_set(payload, '$.RequestedStrategy.ModelId', 'other')", true)]
    public async Task RunThatDoesNotMatchItsScheduledSlotIsQuarantined(string expression, bool keepsId)
    {
        Guid comparisonId;
        Guid runId;
        using (var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("patch")))))
        {
            comparisonId = Create(workflow).Id;
            await workflow.ExecuteAsync(comparisonId, 1);
            runId = Assert.Single(workflow.GetRuns(comparisonId)).Id;
        }
        UpdateHistory($"UPDATE runs SET payload = {expression}");
        using var reopened = Open();
        var run = Assert.Single(reopened.GetRuns(comparisonId));
        Assert.Equal((0, 0, "task", "configuration", RunOutcome.Interrupted),
            (run.Sequence, run.Repetition, run.TaskId, run.ConfigurationId, run.Outcome));
        Assert.Contains("unreadable", run.Diagnostic);
        Assert.Equal(keepsId, run.Id == runId);
        Assert.Equal(1, reopened.QuarantinedHistoryRows);
    }

    [Fact]
    public async Task SwappedRunsAreRecoveredInTheirScheduledSlots()
    {
        Guid comparisonId;
        Guid[] original;
        using (var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("patch")))))
        {
            comparisonId = workflow.CreateComparison([new("task", "commit", "prompt", "environment",
                    TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), ImmutableArray<AcceptanceCheck>.Empty)],
                [new("a", new(ModelStrategyKind.Fixed, "model-a"), [], [], []),
                    new("b", new(ModelStrategyKind.Fixed, "model-b"), [], [], [])], 1).Id;
            await workflow.ExecuteAsync(comparisonId, 2);
            original = [.. workflow.GetRuns(comparisonId).Select(run => run.Id)];
        }
        UpdateHistory("""
            UPDATE runs SET sequence = sequence + 10;
            UPDATE runs SET sequence = 11 - sequence, payload = json_set(payload, '$.Sequence', 11 - sequence);
            """);
        using var reopened = Open();
        var comparison = Assert.Single(reopened.GetComparisons());
        var runs = reopened.GetRuns(comparisonId);
        Assert.Equal([(0, "a"), (1, "b")], runs.Select(run => (run.Sequence, run.ConfigurationId)));
        Assert.All(runs, run => Assert.Equal((RunOutcome.Interrupted, false), (run.Outcome, original.Contains(run.Id))));
        Assert.Equal(2, reopened.QuarantinedHistoryRows);

        string summary = ComparisonSummary.Describe(comparison, runs);
        Assert.Equal(2, summary.Split("1 terminal / 1 planned; 0 in progress; 0 without a Run record").Length - 1);
        Assert.Equal(2, summary.Split("Terminal outcomes: 1 Interrupted").Length - 1);

        string destination = Path.Combine(_root, "swapped.zip");
        reopened.ExportRunEvidence(comparisonId, destination, []);
        using var archive = ZipFile.OpenRead(destination);
        using var json = ReadResults(archive);
        var rows = json.RootElement.GetProperty("runs").EnumerateArray().ToArray();
        Assert.Equal([(0, "a", "model-a"), (1, "b", "model-b")], rows.Select(row => row.GetProperty("run")).Select(run =>
            (run.GetProperty("sequence").GetInt32(), run.GetProperty("configurationId").GetString(),
                run.GetProperty("requestedStrategy").GetProperty("modelId").GetString())));
        Assert.All(rows, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("patch").ValueKind));
    }

    [Fact]
    public async Task RecoveryNeverReusesARunIdThatAnotherRunOwns()
    {
        Guid kept;
        Guid damaged;
        Guid keptRun;
        using (var workflow = Open())
        {
            kept = Create(workflow).Id;
            damaged = Create(workflow).Id;
            await workflow.ExecuteAsync(kept, 1);
            await workflow.ExecuteAsync(damaged, 1);
            keptRun = Assert.Single(workflow.GetRuns(kept)).Id;
        }
        UpdateHistory($$"""
            DELETE FROM runs WHERE comparison = '{{damaged:N}}';
            INSERT INTO quarantined_history VALUES ('runs', '{{keptRun:N}}', '{{damaged:N}}', '{', 0);
            """);
        using var reopened = Open();
        Assert.Equal(keptRun, Assert.Single(reopened.GetRuns(kept)).Id);
        var recovered = Assert.Single(reopened.GetRuns(damaged));
        Assert.NotEqual(keptRun, recovered.Id);
        Assert.Contains("unreadable", recovered.Diagnostic);
    }

    [Fact]
    public async Task DeletingAComparisonNeverDeletesAnotherRunsEvidence()
    {
        Guid keptRun;
        using (var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("kept patch")))))
        {
            var kept = Create(workflow);
            var removed = Create(workflow);
            await workflow.ExecuteAsync(kept.Id, 1);
            await workflow.ExecuteAsync(removed.Id, 1);
            keptRun = Assert.Single(workflow.GetRuns(kept.Id)).Id;
            UpdateHistory($"INSERT INTO quarantined_history VALUES ('runs', '{keptRun:N}', '{removed.Id:N}', '{{', NULL)");

            workflow.DeleteComparison(removed.Id);

            Assert.Equal("kept patch", workflow.GetArtifacts(keptRun).CodePatch);
            Assert.False(workflow.HasPendingArtifactDeletions);
        }
        using var reopened = Open();
        Assert.Equal("kept patch", reopened.GetArtifacts(keptRun).CodePatch);
    }

    [Fact]
    public async Task QueuedDeletionOfALiveRunIsDiscardedWithoutDeletingItsEvidence()
    {
        Guid keptRun;
        var executor = new Executor(new(RunOutcome.Finished, Artifacts: new("kept patch")));
        var deleted = new List<Guid>();
        executor.OnDelete = deleted.Add;
        using (var workflow = Open(executor))
        {
            var kept = Create(workflow);
            await workflow.ExecuteAsync(kept.Id, 1);
            keptRun = Assert.Single(workflow.GetRuns(kept.Id)).Id;
        }
        UpdateHistory($"INSERT INTO pending_artifact_deletions VALUES ('{keptRun:N}')");
        using var reopened = Open(executor);
        Assert.Equal("kept patch", reopened.GetArtifacts(keptRun).CodePatch);
        Assert.Empty(deleted);
        Assert.False(reopened.HasPendingArtifactDeletions);
    }

    [Fact]
    public async Task OmittedOptionalArraysKeepTheComparisonAndItsRuns()
    {
        Guid comparisonId;
        using (var workflow = Open())
        {
            comparisonId = workflow.CreateComparison([new("task", "commit", "prompt", "environment",
                    TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), [new("check", "command", Arguments: ["value"])])],
                [new("configuration", new(ModelStrategyKind.Fixed, "model"), [], [], [], DeniedTools: ["bash"],
                    McpServers: [new("server", ["run"], ["tool"])])], 1).Id;
            await workflow.ExecuteAsync(comparisonId, 1);
        }
        UpdateHistory("""
            UPDATE comparisons SET payload = json_remove(payload, '$.Configurations[0].McpServers',
                '$.Configurations[0].DeniedTools', '$.Tasks[0].Checks[0].Arguments');
            """);
        using var reopened = Open();
        Assert.Equal(comparisonId, Assert.Single(reopened.GetComparisons()).Id);
        Assert.Equal(RunOutcome.Finished, Assert.Single(reopened.GetRuns(comparisonId)).Outcome);
        Assert.Equal(0, reopened.QuarantinedHistoryRows);
    }

    [Fact]
    public void UsageWithoutAggregateCountsDistinguishesUnavailableAndAttributedCounts()
    {
        Assert.Equal(UsageCompleteness.Unavailable, new ReportedUsage().Completeness);
        Assert.Equal(UsageCompleteness.Unavailable, new ReportedUsage(Attribution: []).Completeness);
        Assert.Equal(UsageCompleteness.Partial, new ReportedUsage(Attribution: [null!, new(InputTokens: 1)]).Completeness);
    }

    [Fact]
    public void MissingTaskLimitsAndNullChecksAreQuarantined()
    {
        Guid invalid;
        using (var workflow = Open())
        {
            invalid = Create(workflow).Id;
        }
        string id = Guid.NewGuid().ToString("N");
        UpdateHistory($$$"""
                UPDATE comparisons SET payload = json_set(payload, '$.Tasks[0].Checks', json('[null]')) WHERE id = '{{{invalid:N}}}';
                INSERT INTO tasks VALUES ('{{{id}}}', '{"Id":"{{{id}}}","Draft":{},"Preparation":{}}');
                """);
        using var reopened = Open();
        Assert.Empty(reopened.GetComparisons());
        Assert.Empty(reopened.GetSavedTasks());
        Assert.Equal(2, reopened.QuarantinedHistoryRows);
    }

    [Fact]
    public async Task DeletionSkipsUnsafeQuarantinedIdsAndContinuesAfterAnIoFailure()
    {
        Guid comparisonId;
        var executor = new Executor();
        Guid[] ids;
        using (var workflow = Open(executor))
        {
            comparisonId = Create(workflow, 3).Id;
            await workflow.ExecuteAsync(comparisonId, 3);
            ids = [.. workflow.GetRuns(comparisonId).Select(run => run.Id).Order()];
        }
        UpdateHistory($"UPDATE runs SET id = '../unrelated' WHERE id = '{ids[2]:N}'");
        var attempted = new List<Guid>();
        executor.OnDelete = id =>
        {
            attempted.Add(id);
            if (attempted.Count == 1)
            {
                throw new IOException("Simulated access error.");
            }
        };
        using (var workflow = Open(executor))
        {
            Assert.Throws<IOException>(() => workflow.DeleteComparison(comparisonId));
            Assert.True(workflow.HasPendingArtifactDeletions);
            Assert.Equal(2, attempted.Intersect(ids.Take(2)).Count());
        }
        Guid failed = attempted[0];
        attempted.Clear();
        executor.OnDelete = attempted.Add;
        using var reopened = Open(executor);
        Assert.False(reopened.HasPendingArtifactDeletions);
        Assert.Equal(failed, Assert.Single(attempted));
    }

    [Fact]
    public async Task RedactingRunDataDoesNotRewriteGeneratedArchiveReferences()
    {
        using var workflow = Open(new(new(RunOutcome.Finished, Artifacts: new("content runs"))));
        var comparison = Create(workflow);
        await workflow.ExecuteAsync(comparison.Id, 1);
        string destination = Path.Combine(_root, "references.zip");
        Assert.True(workflow.ExportRunEvidence(comparison.Id, destination, ["runs", "change.patch"]));
        using var archive = ZipFile.OpenRead(destination);
        using var json = ReadResults(archive);
        var row = Assert.Single(json.RootElement.GetProperty("runs").EnumerateArray());
        Assert.Equal("content [REDACTED]", ReadEntry(archive, row.GetProperty("patch").GetString()!));
    }

    private void UpdateHistory(string sql)
    {
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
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
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE runs SET payload = json_set(payload, '$.Outcome', $outcome) WHERE id = $id";
        command.Parameters.AddWithValue("$outcome", (int)RunOutcome.InProgress);
        command.Parameters.AddWithValue("$id", runId.ToString("N"));
        Assert.Equal(1, command.ExecuteNonQuery());

        // A torn final event must not hide earlier valid events or fail the export.
        string events = Path.Combine(_root, "history", "artifacts", runId.ToString("N"), "events.jsonl");
        File.AppendAllText(events, "{");
    }

    private Microsoft.Data.Sqlite.SqliteConnection Connect()
    {
        var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(_root, "history", "history.sqlite")};Pooling=False");
        connection.Open();
        return connection;
    }

    private ComparisonWorkflow Open(Executor? executor = null, IComparisonPreflight? preflight = null) =>
        new(Path.Combine(_root, "history"), executor ?? new(), new Evaluator(), preflight);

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
        public Action<Guid>? OnDelete { get; set; }

        public void DeleteRetainedEvidence(Guid runId) => OnDelete?.Invoke(runId);

        public Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(result ?? new ExecutionResult(RunOutcome.Finished));
    }

    private sealed class CredentialPreflight(string credential) : IComparisonPreflight
    {
        public bool ContainsCredential(string? value) => value?.Contains(credential, StringComparison.Ordinal) == true;
        public Task<ImmutableArray<StrategyAvailability>> DiscoverStrategiesAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Expected no discovery.");
        public Task<PreparedComparison> PrepareAsync(ComparisonDraft draft, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Expected no preparation.");
        public Task RevalidateAsync(PreparedComparison comparison, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Expected no revalidation.");
        public ImmutableArray<ConfigurationControl> DescribeControls() => [];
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
