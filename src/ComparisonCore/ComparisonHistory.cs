using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ComparisonCore;

internal sealed class ComparisonHistory : IDisposable
{
    private const int SchemaVersion = 2;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly string _connectionString;
    private readonly string _artifacts;
    private readonly FileStream _owner;

    public ComparisonHistory(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        _artifacts = Path.Combine(directory, "artifacts");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "history.sqlite"),
            ForeignKeys = true,
            Pooling = false
        }.ToString();

        _owner = new FileStream(Path.Combine(directory, "history.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var version = Command(connection, "PRAGMA user_version", []);
            version.Transaction = transaction;
            long storedVersion = (long)version.ExecuteScalar()!;
            if (storedVersion > SchemaVersion)
            {
                throw new NotSupportedException("Local history was written by a newer version of the app.");
            }
            Execute(transaction, """
                CREATE TABLE IF NOT EXISTS comparisons (
                    id TEXT PRIMARY KEY, started INTEGER NOT NULL DEFAULT 0, payload TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS runs (
                    id TEXT PRIMARY KEY, comparison TEXT NOT NULL REFERENCES comparisons(id),
                    sequence INTEGER NOT NULL, payload TEXT NOT NULL, UNIQUE(comparison, sequence)
                );
                CREATE TABLE IF NOT EXISTS tasks (
                    id TEXT PRIMARY KEY, payload TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS configurations (
                    id TEXT PRIMARY KEY, payload TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS quarantined_history (
                    source TEXT NOT NULL, id TEXT NOT NULL, comparison TEXT, payload TEXT NOT NULL,
                    sequence INTEGER,
                    PRIMARY KEY(source, id)
                );
                CREATE TABLE IF NOT EXISTS pending_artifact_deletions (
                    id TEXT PRIMARY KEY
                );
                """);
            if (storedVersion == 1)
            {
                Execute(transaction, "ALTER TABLE quarantined_history ADD COLUMN sequence INTEGER");
            }
            var plans = new Dictionary<Guid, List<(TaskDefinition Task, int Repetition, Configuration Configuration)>>();
            Quarantine<Comparison>(transaction, "comparisons", (id, _, _, row) =>
            {
                if (Key(row.Id) != id || row.Tasks.IsDefaultOrEmpty || row.Configurations.IsDefaultOrEmpty ||
                    row.Repetitions <= 0 || (long)row.Tasks.Length * row.Configurations.Length * row.Repetitions > ComparisonWorkflow.MaxPlannedRuns ||
                    !row.Tasks.All(task => task is not null && Text(task.Id) && Text(task.StartingCommit) &&
                        Text(task.PreparedEnvironment) && task.Prompt is not null && ValidItems(task.Checks) &&
                        task.Checks.All(check => Text(check.Id) && check.Command is not null &&
                            ValidItems(check.Arguments, optional: true))) ||
                    !row.Configurations.All(config => config is not null && Text(config.Id) && ValidStrategy(config.Strategy) &&
                        ValidItems(config.Tools) && ValidItems(config.Permissions) &&
                        ValidItems(config.InitialContext) && ValidItems(config.DeniedTools, optional: true) && ValidServers(config.McpServers)))
                {
                    return false;
                }
                plans.Add(row.Id, ComparisonWorkflow.Schedule(row));
                return true;
            });
            Quarantine<Run>(transaction, "runs", (id, owner, sequence, row) =>
                Key(row.Id) == id && Key(row.ComparisonId) == owner && row.Sequence == sequence &&
                plans.TryGetValue(row.ComparisonId, out var plan) && (uint)row.Sequence < (uint)plan.Count &&
                plan[row.Sequence] is var slot && row.TaskId == slot.Task.Id && row.ConfigurationId == slot.Configuration.Id &&
                row.Repetition == slot.Repetition && (row.RequestedStrategy is null || row.RequestedStrategy == slot.Configuration.Strategy) &&
                Enum.IsDefined(row.Outcome) &&
                (row.AgentOutcome is null || Enum.IsDefined(row.AgentOutcome.Value)) &&
                (row.Cleanup is null || Enum.IsDefined(row.Cleanup.Value)) &&
                (row.Usage?.Attribution is not { } attribution || ValidItems(attribution)) &&
                (row.Models is null || (!row.Models.ModelIds.IsDefault && row.Models.ModelIds.All(Text))) &&
                (row.Evaluation is null || (ValidItems(row.Evaluation.Commands) && row.Evaluation.Commands.All(command =>
                    Text(command.CheckId) && Enum.IsDefined(command.Outcome) && ValidItems(command.Tests) &&
                    command.Tests.All(test => Text(test.Name) && Enum.IsDefined(test.Outcome))))));
            Quarantine<SavedTask>(transaction, "tasks", (id, _, _, row) =>
                Key(row.Id) == id && row.Draft is { Limits: not null } draft &&
                new[] { draft.RepositoryPath, draft.Commit, draft.Prompt, draft.Packages, draft.SetupCommand, draft.AcceptanceCommand }
                    .All(value => value is not null) && ValidItems(draft.AcceptanceArguments) &&
                row.Preparation is not null && Enum.IsDefined(row.Preparation.Status));
            Quarantine<SavedConfiguration>(transaction, "configurations", (id, _, _, row) =>
                Key(row.Id) == id && row.Draft is not null && Text(row.Draft.Name) && ValidStrategy(row.Draft.Strategy) &&
                ValidItems(row.Draft.AvailableTools, optional: true) && ValidItems(row.Draft.DeniedTools, optional: true) &&
                ValidServers(row.Draft.McpServers));
            Execute(transaction, """
                UPDATE runs SET payload = json_set(payload, '$.Outcome', $interrupted)
                WHERE json_extract(payload, '$.Outcome') = $inProgress;
                """, ("$interrupted", (int)RunOutcome.Interrupted), ("$inProgress", (int)RunOutcome.InProgress));
            Execute(transaction, $"PRAGMA user_version = {SchemaVersion}");
            transaction.Commit();
        }
        catch
        {
            _owner.Dispose();
            throw;
        }
    }

    private static bool ValidItems<T>(ImmutableArray<T> items, bool optional = false) where T : class =>
        items.IsDefault ? optional : items.All(item => item is not null);

    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value);

    private static bool ValidStrategy(ModelStrategy? strategy) => strategy is not null && Enum.IsDefined(strategy.Kind) &&
        (strategy.Kind != ModelStrategyKind.Fixed || Text(strategy.ModelId));

    private static bool ValidServers(ImmutableArray<McpServerSettings> servers) =>
        ValidItems(servers, optional: true) && (servers.IsDefault ||
            servers.All(server => Text(server.Name) && ValidItems(server.Command) && ValidItems(server.AllowedTools)));

    private static void Quarantine<T>(SqliteTransaction transaction, string table,
        Func<string, string?, long?, T, bool> valid)
    {
        string ownerColumn = table == "runs" ? "comparison" : "NULL";
        string sequenceColumn = table == "runs" ? "sequence" : "NULL";
        var corrupt = new List<string>();
        using (var command = Command(transaction.Connection!, $"SELECT id, {ownerColumn}, payload, {sequenceColumn} FROM {table}", []))
        {
            command.Transaction = transaction;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string id = reader.GetString(0);
                try
                {
                    if (JsonSerializer.Deserialize<T>(reader.GetString(2)) is { } row &&
                        valid(id, reader.IsDBNull(1) ? null : reader.GetString(1),
                            reader.IsDBNull(3) ? null : reader.GetInt64(3), row))
                    {
                        continue;
                    }
                }
                catch (Exception exception) when (exception is JsonException or ArgumentException)
                {
                    // Retain the invalid payload separately rather than failing the entire history.
                }
                corrupt.Add(id);
            }
        }
        foreach (string id in corrupt)
        {
            if (table == "comparisons")
            {
                Execute(transaction, """
                        INSERT OR REPLACE INTO quarantined_history
                        SELECT 'runs', id, comparison, payload, sequence FROM runs WHERE comparison = $id;
                        DELETE FROM runs WHERE comparison = $id;
                        """, ("$id", id));
            }
            Execute(transaction, $"""
                    INSERT OR REPLACE INTO quarantined_history
                    SELECT $source, id, {ownerColumn}, payload, {sequenceColumn} FROM {table} WHERE id = $id;
                    DELETE FROM {table} WHERE id = $id;
                    """, ("$source", table), ("$id", id));
        }
    }

    public int QuarantinedRows => ReadScalar<int>("SELECT count(*) FROM quarantined_history");

    public Dictionary<long, QuarantinedRunSlot> ReadQuarantinedRunSlots(Guid comparisonId)
    {
        var slots = new Dictionary<long, QuarantinedRunSlot>();
        using var connection = new SqliteConnection(_connectionString);
        using var command = Command(connection, """
            SELECT sequence, id, EXISTS (SELECT 1 FROM runs WHERE runs.id = quarantined_history.id),
                CASE WHEN json_valid(payload) AND json_type(payload) = 'object' THEN json_extract(payload, '$.TaskId') END,
                CASE WHEN json_valid(payload) AND json_type(payload) = 'object' THEN json_extract(payload, '$.ConfigurationId') END,
                CASE WHEN json_valid(payload) AND json_type(payload) = 'object' THEN json_extract(payload, '$.Repetition') END
            FROM quarantined_history
            WHERE source = 'runs' AND comparison = $id AND sequence IS NOT NULL
            ORDER BY rowid DESC
            """, [("$id", Key(comparisonId))]);
        connection.Open();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            slots.TryAdd(reader.GetInt64(0), new(reader.GetString(1), reader.GetBoolean(2),
                reader.GetValue(3), reader.GetValue(4), reader.GetValue(5)));
        }
        return slots;
    }

    public bool HasPendingArtifactDeletions => ReadScalar<int>("SELECT count(*) FROM pending_artifact_deletions") != 0;

    public void DeleteComparison(Guid comparisonId)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        var id = ("$id", (object)Key(comparisonId));
        Execute(transaction, """
                INSERT OR IGNORE INTO pending_artifact_deletions
                    SELECT id FROM runs WHERE comparison = $id
                    UNION SELECT id FROM quarantined_history WHERE source = 'runs' AND comparison = $id
                        AND id NOT IN (SELECT id FROM runs WHERE comparison <> $id);
                DELETE FROM runs WHERE comparison = $id;
                DELETE FROM quarantined_history WHERE source = 'runs' AND comparison = $id;
                """, id);
        if (Execute(transaction, "DELETE FROM comparisons WHERE id = $id", id) != 1)
        {
            throw new KeyNotFoundException($"No Comparison with ID {comparisonId}.");
        }
        transaction.Commit();
    }

    public void FinishArtifactDeletions(Action<Guid> deleteExternalEvidence)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        var ids = new List<string>();
        using (var command = Command(connection, "SELECT id FROM pending_artifact_deletions", []))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                ids.Add(reader.GetString(0));
            }
        }
        ExceptionDispatchInfo? failure = null;
        foreach (string id in ids)
        {
            try
            {
                // An entry a retained Run still owns is stale; drop it without touching that Run's evidence.
                using var owned = Command(connection, """
                    SELECT EXISTS (SELECT 1 FROM runs WHERE id = $id)
                        OR EXISTS (SELECT 1 FROM quarantined_history WHERE source = 'runs' AND id = $id)
                    """, [("$id", id)]);
                if ((long)owned.ExecuteScalar()! == 0 && Guid.TryParseExact(id, "N", out Guid runId) && id == Key(runId))
                {
                    DeleteLocalArtifacts(runId);
                    deleteExternalEvidence(runId);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failure ??= ExceptionDispatchInfo.Capture(exception);
                continue;
            }
            using var command = Command(connection, "DELETE FROM pending_artifact_deletions WHERE id = $id", [("$id", id)]);
            command.ExecuteNonQuery();
        }
        failure?.Throw();
    }

    private void DeleteLocalArtifacts(Guid runId)
    {
        string directory = Path.Combine(_artifacts, Key(runId));
        foreach (string path in new[] { _artifacts, directory })
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                throw new IOException("Local evidence deletion requires a regular artifact directory.");
            }
        }
        foreach (string name in new[] { "change.patch", "change.patch.tmp", "transcript.txt", "transcript.txt.tmp", "events.jsonl" })
        {
            File.Delete(Path.Combine(directory, name));
        }
        if (!Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
        }
    }
    public void Add(Comparison comparison) =>
        Write("INSERT INTO comparisons(id, payload) VALUES($id, $payload)",
            ("$id", Key(comparison.Id)), ("$payload", JsonSerializer.Serialize(comparison)));

    public Comparison ReadComparison(Guid id) =>
        Read<Comparison>("SELECT payload FROM comparisons WHERE id = $id", ("$id", Key(id))).SingleOrDefault()
            ?? throw new KeyNotFoundException($"No Comparison with ID {id}.");

    public ImmutableArray<Comparison> ReadComparisons() =>
        Read<Comparison>("SELECT payload FROM comparisons ORDER BY rowid DESC");

    public ImmutableArray<Comparison> ReadStartedComparisons() =>
        Read<Comparison>("SELECT payload FROM comparisons WHERE started = 1");

    public void StartComparison(Guid id)
    {
        if (Write("UPDATE comparisons SET started = 1 WHERE id = $id AND started = 0", ("$id", Key(id))) != 1)
        {
            throw new InvalidOperationException("This Comparison has already started. Create a fresh Comparison to run again.");
        }
    }

    public void Save(SavedTask task) =>
        Write("INSERT INTO tasks(id, payload) VALUES($id, $payload) ON CONFLICT(id) DO UPDATE SET payload = excluded.payload",
            ("$id", Key(task.Id)), ("$payload", JsonSerializer.Serialize(task)));

    public SavedTask? ReadTask(Guid id) =>
        Read<SavedTask>("SELECT payload FROM tasks WHERE id = $id", ("$id", Key(id))).SingleOrDefault();

    public ImmutableArray<SavedTask> ReadTasks() =>
        Read<SavedTask>("SELECT payload FROM tasks ORDER BY rowid DESC");

    public void Save(SavedConfiguration configuration) =>
        Write("INSERT INTO configurations(id, payload) VALUES($id, $payload) ON CONFLICT(id) DO UPDATE SET payload = excluded.payload",
            ("$id", Key(configuration.Id)), ("$payload", JsonSerializer.Serialize(configuration)));

    public ImmutableArray<SavedConfiguration> ReadConfigurations() =>
        Read<SavedConfiguration>("SELECT payload FROM configurations ORDER BY rowid");

    public void Add(Run run) =>
        Write("INSERT INTO runs(id, comparison, sequence, payload) VALUES($id, $comparison, $sequence, $payload)",
            ("$id", Key(run.Id)), ("$comparison", Key(run.ComparisonId)), ("$sequence", run.Sequence),
            ("$payload", JsonSerializer.Serialize(run)));

    public void Save(Run run) =>
        Write("UPDATE runs SET payload = $payload WHERE id = $id",
            ("$id", Key(run.Id)), ("$payload", JsonSerializer.Serialize(run)));

    public ImmutableArray<Run> ReadRuns(Guid comparisonId) =>
        Read<Run>("SELECT payload FROM runs WHERE comparison = $id ORDER BY sequence", ("$id", Key(comparisonId)));

    public void SetHumanReview(Guid runId, string? note)
    {
        if (Write("""
            UPDATE runs SET payload = json_set(payload, '$.HumanReview', $note)
            WHERE id = $id AND json_extract(payload, '$.Outcome') <> $inProgress
            """, ("$id", Key(runId)), ("$note", (object?)note ?? DBNull.Value), ("$inProgress", (int)RunOutcome.InProgress)) != 1)
        {
            throw new InvalidOperationException("Only a known terminal Run can be reviewed.");
        }
    }

    public void SaveArtifacts(Guid runId, RunArtifacts artifacts)
    {
        string directory = Path.Combine(_artifacts, Key(runId));
        Directory.CreateDirectory(directory);
        WriteArtifact(directory, "change.patch", artifacts.CodePatch);
        WriteArtifact(directory, "transcript.txt", artifacts.Transcript);
    }

    public RunArtifacts ReadArtifacts(Guid runId)
    {
        RequireRun(runId);
        string directory = Path.Combine(_artifacts, Key(runId));
        return new(ReadArtifact(Path.Combine(directory, "change.patch"), StrictUtf8),
            ReadArtifact(Path.Combine(directory, "transcript.txt"), StrictUtf8));
    }

    /// <summary>Appends one event line; a crash can leave only the last line incomplete.</summary>
    public void AppendEvent(RunEvent runEvent)
    {
        string directory = Path.Combine(_artifacts, Key(runEvent.RunId));
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "events.jsonl"), JsonSerializer.Serialize(runEvent) + "\n");
    }

    public ImmutableArray<RunEvent> ReadEvents(Guid runId)
    {
        RequireRun(runId);
        if (ReadArtifact(Path.Combine(_artifacts, Key(runId), "events.jsonl")) is not { } text)
        {
            return [];
        }
        var events = ImmutableArray.CreateBuilder<RunEvent>();
        foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (JsonSerializer.Deserialize<RunEvent>(line) is { } runEvent && runEvent.RunId == runId)
                {
                    events.Add(runEvent);
                }
            }
            catch (JsonException)
            {
                // A torn line from an interrupted write is skipped; the events before it remain.
            }
        }
        return events.ToImmutable();
    }

    private void RequireRun(Guid runId)
    {
        if (Read<Run>("SELECT payload FROM runs WHERE id = $id", ("$id", Key(runId))).IsEmpty)
        {
            throw new KeyNotFoundException($"No Run with ID {runId}.");
        }
    }

    public void Dispose() => _owner.Dispose();

    private int Write(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(_connectionString);
        using var command = Command(connection, sql, parameters);
        connection.Open();
        return command.ExecuteNonQuery();
    }

    private static int Execute(SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(transaction.Connection!, sql, parameters);
        command.Transaction = transaction;
        return command.ExecuteNonQuery();
    }

    private T ReadScalar<T>(string sql)
    {
        using var connection = new SqliteConnection(_connectionString);
        using var command = Command(connection, sql, []);
        connection.Open();
        return (T)Convert.ChangeType(command.ExecuteScalar()!, typeof(T));
    }

    private ImmutableArray<T> Read<T>(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(_connectionString);
        using var command = Command(connection, sql, parameters);
        connection.Open();
        using var reader = command.ExecuteReader();
        var rows = ImmutableArray.CreateBuilder<T>();
        while (reader.Read())
        {
            rows.Add(JsonSerializer.Deserialize<T>(reader.GetString(0)) ?? throw new InvalidDataException("Missing history payload."));
        }
        return rows.ToImmutable();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return command;
    }

    private static string Key(Guid id) => id.ToString("N");

    private static string? ReadArtifact(string path, Encoding? encoding = null)
    {
        try
        {
            // Events are appended while a Run is active; reading must not block or be blocked by that writer.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, encoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            // A damaged text artifact is unavailable; never present replacement bytes as a usable patch.
            return null;
        }
    }

    private static void WriteArtifact(string directory, string name, string? content)
    {
        if (content is null)
        {
            return;
        }
        string path = Path.Combine(directory, name);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>A quarantined Run's slot, its ID, and the Task, Configuration, and repetition its payload names, if readable.</summary>
internal sealed record QuarantinedRunSlot(string Id, bool InUse, object TaskId, object ConfigurationId, object Repetition)
{
    public bool Belongs(string taskId, string configurationId, int repetition) =>
        !InUse && Guid.TryParseExact(Id, "N", out Guid id) && Id == id.ToString("N") &&
        Unnamed(TaskId, taskId) && Unnamed(ConfigurationId, configurationId) &&
        (Repetition is DBNull || Repetition is long saved && saved == repetition);

    // A blank or missing name is unreadable, not a different slot.
    private static bool Unnamed(object saved, string planned) =>
        saved is DBNull || saved is string name && (string.IsNullOrWhiteSpace(name) || name == planned);
}
