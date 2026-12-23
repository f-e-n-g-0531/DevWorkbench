using System.Globalization;
using DevWorkbench.Core;
using Microsoft.Data.Sqlite;

namespace DevWorkbench.TaskHost;

internal sealed class StateStore
{
    private const string TaskColumns =
        "id, workspace_id, kind, snapshot_id, input_json, status, progress, message, error, submitted, started, finished, seq";
    private readonly string connectionString;

    internal StateStore(string root)
    {
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "workbench.sqlite3"),
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString();

        using var db = Open();
        using var version = Command(db, "PRAGMA user_version");
        var current = (long)version.ExecuteScalar()!;
        if (current == 1)
            return;
        if (current != 0)
            throw new InvalidOperationException($"Unsupported DevWorkbench database schema {current}.");

        using var wal = Command(db, "PRAGMA journal_mode = WAL");
        wal.ExecuteScalar();
        using var transaction = db.BeginTransaction();
        using var initialize = Command(db, """
            CREATE TABLE workspaces (
                id TEXT PRIMARY KEY, identity TEXT NOT NULL UNIQUE, path TEXT NOT NULL, last_opened TEXT NOT NULL
            );
            CREATE INDEX workspace_recent ON workspaces(last_opened DESC, id);
            CREATE TABLE snapshots (
                id TEXT PRIMARY KEY, definition TEXT NOT NULL, sha256 TEXT NOT NULL, length INTEGER NOT NULL,
                created TEXT NOT NULL, file_id TEXT NOT NULL UNIQUE
            );
            CREATE TABLE tasks (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE,
                workspace_id TEXT NOT NULL REFERENCES workspaces(id), kind TEXT NOT NULL,
                snapshot_id TEXT REFERENCES snapshots(id), input_json TEXT, status TEXT NOT NULL,
                progress INTEGER NOT NULL CHECK(progress BETWEEN 0 AND 100),
                message TEXT, error TEXT, submitted TEXT NOT NULL, started TEXT, finished TEXT
            );
            CREATE INDEX task_queue ON tasks(status, seq);
            CREATE INDEX workspace_tasks ON tasks(workspace_id, seq DESC);
            CREATE TABLE evidence (
                id TEXT PRIMARY KEY, task_id TEXT NOT NULL REFERENCES tasks(id), kind TEXT NOT NULL, name TEXT NOT NULL,
                sha256 TEXT NOT NULL, length INTEGER NOT NULL, created TEXT NOT NULL
            );
            CREATE INDEX task_evidence ON evidence(task_id, id);
            PRAGMA user_version = 1;
            """);
        initialize.Transaction = transaction;
        initialize.ExecuteNonQuery();
        transaction.Commit();
    }

    internal sealed record WorkspaceRow(Guid Id, string Identity, string Path, DateTimeOffset LastOpened)
    {
        internal WorkspaceRecord ToRecord(WorkspaceAvailability availability) => new(Id, Path, LastOpened, availability);
    }

    internal WorkspaceRow OpenWorkspace(WindowsDirectory directory) =>
        Query("""
            INSERT INTO workspaces (id, identity, path, last_opened) VALUES ($id, $identity, $path, $now)
            ON CONFLICT(identity) DO UPDATE SET path = excluded.path, last_opened = excluded.last_opened
            RETURNING id, identity, path, last_opened
            """, ReadWorkspace, ("$id", Guid.NewGuid()), ("$identity", directory.Identity),
            ("$path", directory.Path), ("$now", Now()))[0];

    internal WorkspaceRow? GetWorkspace(Guid id) =>
        Query("SELECT id, identity, path, last_opened FROM workspaces WHERE id = $id",
            ReadWorkspace, ("$id", id)).SingleOrDefault();

    internal WorkspaceRow[] RecentWorkspaces() =>
        Query("SELECT id, identity, path, last_opened FROM workspaces ORDER BY last_opened DESC, id LIMIT 20", ReadWorkspace);

    internal WorkTaskRecord? GetTask(Guid id) =>
        Query($"SELECT {TaskColumns} FROM tasks WHERE id = $id", ReadTask, ("$id", id)).SingleOrDefault();

    internal WorkTaskRecord[] ListTasks(Wire.TaskPage page) =>
        Query($"""
            SELECT {TaskColumns} FROM tasks WHERE workspace_id = $workspace AND seq < $before
            ORDER BY seq DESC LIMIT $limit
            """, ReadTask, ("$workspace", page.WorkspaceId), ("$before", page.BeforeSequence ?? long.MaxValue),
            ("$limit", page.Limit));

    internal WorkTaskRecord InsertTask(SubmitTaskRequest request) =>
        Query($"""
            INSERT INTO tasks (id, workspace_id, kind, snapshot_id, input_json, status, progress, submitted)
            VALUES ($id, $workspace, $kind, $snapshot, $input, 'Queued', 0, $now)
            RETURNING {TaskColumns}
            """, ReadTask, ("$id", request.Id), ("$workspace", request.WorkspaceId), ("$kind", request.Kind),
            ("$snapshot", request.SnapshotId), ("$input", request.InputJson), ("$now", Now()))[0];

    internal WorkTaskRecord? StartNextTask() =>
        Query($"""
            UPDATE tasks SET status = 'Running', started = $now
            WHERE seq = (SELECT seq FROM tasks WHERE status = 'Queued' ORDER BY seq LIMIT 1)
            RETURNING {TaskColumns}
            """, ReadTask, ("$now", Now())).SingleOrDefault();

    internal WorkTaskRecord MarkStopping(WorkTaskRecord task) =>
        Query($"""
            UPDATE tasks SET status = 'CancellationRequested' WHERE id = $id AND status = 'Running'
            RETURNING {TaskColumns}
            """, ReadTask, ("$id", task.Id))[0];

    internal WorkTaskRecord Finish(Guid id, WorkTaskStatus status, string? error = null) =>
        Query($"""
            UPDATE tasks SET status = $status, error = $error, finished = $now,
                progress = CASE WHEN $status = 'Succeeded' THEN 100 ELSE progress END
            WHERE id = $id AND status IN ('Queued', 'Running', 'CancellationRequested')
            RETURNING {TaskColumns}
            """, ReadTask, ("$id", id), ("$status", status.ToString()), ("$error", error), ("$now", Now()))[0];

    internal void ReportProgress(Guid id, int progress, string? message) =>
        Execute("""
            UPDATE tasks SET progress = $progress, message = $message
            WHERE id = $id AND progress <= $progress AND status IN ('Running', 'CancellationRequested')
            """, ("$id", id), ("$progress", progress), ("$message", message));

    internal void RecoverTasks() =>
        Execute("""
            UPDATE tasks SET
                finished = $now,
                error = CASE WHEN status = 'Queued' THEN 'Host exited before the task started.'
                             ELSE 'Host exited before recording a terminal result.' END,
                status = CASE WHEN status = 'Queued' THEN 'Cancelled' ELSE 'Interrupted' END
            WHERE status IN ('Queued', 'Running', 'CancellationRequested')
            """, ("$now", Now()));

    internal bool HasPendingTasks() =>
        Query("""
            SELECT 1 FROM tasks WHERE status IN ('Queued', 'Running', 'CancellationRequested') LIMIT 1
            """, reader => reader.GetInt32(0)).Length != 0;

    internal sealed record SnapshotRow(DiffSnapshotRecord Record, Guid FileId, string DefinitionJson);

    internal SnapshotRow? GetSnapshot(Guid id) =>
        Query("""
            SELECT id, definition, sha256, length, created, file_id FROM snapshots WHERE id = $id
            """, ReadSnapshot, ("$id", id)).SingleOrDefault();

    internal bool TryAddSnapshot(DiffSnapshotRecord record, Guid fileId, string definition) =>
        Execute("""
            INSERT INTO snapshots (id, definition, sha256, length, created, file_id)
            VALUES ($id, $definition, $hash, $length, $now, $file) ON CONFLICT(id) DO NOTHING
            """, ("$id", record.Id), ("$definition", definition), ("$hash", record.BodySha256),
            ("$length", record.BodyLength), ("$now", record.CreatedUtc), ("$file", fileId)) == 1;

    internal void AddEvidence(EvidenceRecord record)
    {
        if (Execute("""
            INSERT INTO evidence (id, task_id, kind, name, sha256, length, created)
            SELECT $id, $task, $kind, $name, $hash, $length, $now
            WHERE EXISTS (SELECT 1 FROM tasks WHERE id = $task AND status IN ('Running', 'CancellationRequested'))
            """, ("$id", record.Id), ("$task", record.TaskId), ("$kind", record.Kind), ("$name", record.Name),
            ("$hash", record.Sha256), ("$length", record.Length), ("$now", record.CreatedUtc)) != 1)
            throw new InvalidOperationException("Evidence can only be published while the task is active.");
    }

    internal EvidenceRecord? GetEvidence(Guid id) =>
        Query("SELECT id, task_id, kind, name, sha256, length, created FROM evidence WHERE id = $id",
            ReadEvidence, ("$id", id)).SingleOrDefault();

    internal EvidenceRecord[] ListEvidence(Wire.EvidencePage page) =>
        Query("""
            SELECT id, task_id, kind, name, sha256, length, created FROM evidence
            WHERE task_id = $task AND rowid > CASE WHEN $after = '' THEN 0 ELSE
                (SELECT rowid FROM evidence WHERE task_id = $task AND id = $after) END
            ORDER BY rowid LIMIT $limit
            """, ReadEvidence, ("$task", page.TaskId), ("$after", page.AfterId?.ToString() ?? ""), ("$limit", page.Limit));

    internal HashSet<Guid> ReferencedFileIds() =>
        Query("SELECT file_id FROM snapshots UNION ALL SELECT id FROM evidence", reader => Guid.Parse(reader.GetString(0)))
            .ToHashSet();

    private static WorkspaceRow ReadWorkspace(SqliteDataReader reader) =>
        new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), ReadDate(reader, 3));

    private static WorkTaskRecord ReadTask(SqliteDataReader reader) =>
        new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2),
            reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)), Text(reader, 4),
            Enum.Parse<WorkTaskStatus>(reader.GetString(5)), reader.GetInt32(6), Text(reader, 7), Text(reader, 8),
            ReadDate(reader, 9), reader.IsDBNull(10) ? null : ReadDate(reader, 10),
            reader.IsDBNull(11) ? null : ReadDate(reader, 11), reader.GetInt64(12));

    private static SnapshotRow ReadSnapshot(SqliteDataReader reader)
    {
        var definition = reader.GetString(1);
        var record = new DiffSnapshotRecord(Guid.Parse(reader.GetString(0)),
            System.Text.Json.JsonSerializer.Deserialize<DiffSnapshotDefinition>(definition, Wire.Json)!,
            reader.GetString(2), reader.GetInt64(3), ReadDate(reader, 4));
        return new(record, Guid.Parse(reader.GetString(5)), definition);
    }

    private static EvidenceRecord ReadEvidence(SqliteDataReader reader) =>
        new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetInt64(5), ReadDate(reader, 6));

    private static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    private static DateTimeOffset ReadDate(SqliteDataReader reader, int column) =>
        DateTimeOffset.Parse(reader.GetString(column), CultureInfo.InvariantCulture);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var durability = Command(db, "PRAGMA synchronous = FULL");
            durability.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private T[] Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        using var db = Open();
        using var command = Command(db, sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
            rows.Add(map(reader));
        return rows.ToArray();
    }

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var db = Open();
        using var command = Command(db, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = value switch
            {
                Guid id => id.ToString(),
                DateTimeOffset date => date.ToString("O"),
                null => DBNull.Value,
                _ => value
            };
            command.Parameters.AddWithValue(name, parameter);
        }
        return command;
    }
}
