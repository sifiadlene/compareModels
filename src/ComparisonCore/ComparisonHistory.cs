using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ComparisonCore;

internal sealed class ComparisonHistory : IDisposable
{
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
            Write("""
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
                UPDATE runs SET payload = json_set(payload, '$.Outcome', $interrupted)
                WHERE json_extract(payload, '$.Outcome') = $inProgress;
                """, ("$interrupted", (int)RunOutcome.Interrupted), ("$inProgress", (int)RunOutcome.InProgress));
        }
        catch
        {
            _owner.Dispose();
            throw;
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
        return new(ReadArtifact(Path.Combine(directory, "change.patch")), ReadArtifact(Path.Combine(directory, "transcript.txt")));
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

    private static string? ReadArtifact(string path)
    {
        try
        {
            // Events are appended while a Run is active; reading must not block or be blocked by that writer.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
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
        File.Move(temporary, path);
    }
}
