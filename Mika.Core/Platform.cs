using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Mika.Core;

public sealed class PlatformStore(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public static PlatformStore? Current { get; set; }

    SqliteConnection Open()
    {
        Directory.CreateDirectory(Root);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(Root, "platform.db"), Pooling = false }.ToString());
        try
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = """
                CREATE TABLE IF NOT EXISTS records(kind TEXT,id TEXT,data TEXT,PRIMARY KEY(kind,id));
                CREATE INDEX IF NOT EXISTS by_kind ON records(kind);
                CREATE INDEX IF NOT EXISTS log_trim ON records(kind)
                    WHERE kind='history' AND json_extract(data,'$.Action') <> '快照';
                """;
            setup.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public void Put<T>(string kind, string id, T value)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = value is null ? "DELETE FROM records WHERE kind=$k AND id=$i"
            : "INSERT OR REPLACE INTO records VALUES($k,$i,$v)";
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$i", id);
        cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(value));
        cmd.ExecuteNonQuery();
        if (value != null && kind is "jobs" or "space" or "history")
        {
            cmd.CommandText = TrimSql(kind);
            cmd.ExecuteNonQuery();
        }
    }

    static string TrimSql(string kind)
    {
        string predicate = kind == "history" ? "kind='history' AND json_extract(data,'$.Action') <> '快照'" : "kind=$k";
        return $"""
            DELETE FROM records WHERE rowid IN (
                SELECT rowid FROM records WHERE {predicate}
                ORDER BY rowid DESC LIMIT -1 OFFSET COALESCE(
                    (SELECT CAST(data AS INTEGER) FROM records WHERE kind='limits' AND id=$k), 10000)
            )
            """;
    }

    static SqliteCommand PrepareHistoryInsert(SqliteConnection db, SqliteTransaction? transaction = null)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO records VALUES('history',$id,$data)";
        command.Parameters.Add("$id", SqliteType.Text);
        command.Parameters.Add("$data", SqliteType.Text);
        command.Prepare();
        return command;
    }

    // Snapshots are outside the ordinary history limit. Only hold the database
    // transaction for a bounded group of already published backup files.
    internal void LogSnapshots(ReadOnlySpan<Operation> copies)
    {
        if (copies.IsEmpty) return;
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var insert = PrepareHistoryInsert(db, transaction);
        foreach (var copy in copies)
        {
            if (copy.Action != "快照" || copy.Snapshot == null) throw new ArgumentException(nameof(copies));
            insert.Parameters[0].Value = NewId();
            insert.Parameters[1].Value = JsonSerializer.Serialize(copy);
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // The Shell reports a single batch result. Persist every selected path together
    // after the call returns. No transaction spans the file operation itself.
    internal void LogDeletion(FileAction action, string[] paths, string target, string batch, string result)
    {
        if (action is not (FileAction.Delete or FileAction.PermanentDelete))
            throw new ArgumentOutOfRangeException(nameof(action));
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var insert = PrepareHistoryInsert(db, transaction);
        var time = DateTimeOffset.UtcNow;
        string verb = action.ToString();
        foreach (string path in paths)
        {
            insert.Parameters[0].Value = NewId();
            insert.Parameters[1].Value = JsonSerializer.Serialize(
                new Operation(time, verb, path, target, "Shell", result, null, batch));
            insert.ExecuteNonQuery();
        }
        using var trim = db.CreateCommand();
        trim.Transaction = transaction;
        trim.CommandText = TrimSql("history");
        trim.Parameters.AddWithValue("$k", "history");
        trim.ExecuteNonQuery();
        transaction.Commit();
    }

    // Workers share the connection only while the queue is active. Serialize writes,
    // commit each file independently, and never keep a transaction across a pause.
    public sealed class TransferHistory : IDisposable
    {
        readonly object gate = new();
        readonly SqliteConnection db;
        internal PlatformStore Store { get; }
        readonly SqliteCommand insert, trim;

        public TransferHistory(PlatformStore store)
        {
            Store = store;
            db = store.Open();
            try
            {
                using var setup = db.CreateCommand();
                setup.CommandText = "PRAGMA journal_mode";
                if (setup.ExecuteScalar() is "delete")
                {
                    setup.CommandText = "PRAGMA journal_mode=TRUNCATE";
                    setup.ExecuteNonQuery();
                }
                insert = PrepareHistoryInsert(db);
                trim = db.CreateCommand();
                trim.CommandText = TrimSql("history");
                trim.Parameters.AddWithValue("$k", "history");
                trim.Prepare();
            }
            catch { db.Dispose(); throw; }
        }

        internal void Record(string action, string source, string target)
        {
            var data = JsonSerializer.Serialize(
                new Operation(DateTimeOffset.UtcNow, action, source, target, "传输", "成功", null, null));
            lock (gate)
            {
                insert.Parameters[0].Value = NewId();
                insert.Parameters[1].Value = data;
                insert.ExecuteNonQuery();
                trim.ExecuteNonQuery();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                trim.Dispose();
                insert.Dispose();
                db.Dispose();
            }
        }
    }

    public void SetLimit(string kind,int count)
    {
        if (kind is not ("jobs" or "space" or "history") || count is < 100 or > 1000000)
            throw new ArgumentOutOfRangeException(nameof(count));
        Put("limits",kind,count);
    }

    public IEnumerable<T> List<T>(string kind)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT data FROM records WHERE kind=$k ORDER BY rowid DESC";
        cmd.Parameters.AddWithValue("$k", kind);
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) yield return JsonSerializer.Deserialize<T>(rows.GetString(0))!;
    }

    internal IEnumerable<(long Row, Operation Record)> Snapshots(long before, CancellationToken token)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT rowid, data FROM records
            WHERE kind='history' AND rowid<$before AND json_extract(data,'$.Action')='快照'
            ORDER BY rowid DESC
            """;
        command.Parameters.AddWithValue("$before", before);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            yield return (rows.GetInt64(0), JsonSerializer.Deserialize<Operation>(rows.GetString(1))!);
        }
    }

    public static string NewId() => Guid.NewGuid().ToString("N");
    public void Log(string action, string path, string target, string source, string result,
        string? hash = null, string? batch = null, string? identity = null) =>
        Put("history", NewId(), new Operation(DateTimeOffset.UtcNow, action, path, target, source, result, hash, batch, identity));

    public async Task<T> Run<T>(string name, Func<CancellationToken,T> work, CancellationToken token)
    {
        string id = NewId();
        Put("jobs", id, $"{DateTime.Now:g} {name} 排队");
        var job = new PlatformJob(name);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token,job.StopToken);
        token = linked.Token;
        try
        {
            await job.Enter(token).ConfigureAwait(false);
            Put("jobs", id, $"{DateTime.Now:g} {name} 执行中");
            T value = await Task.Run(() => job.Invoke(work,token), token).ConfigureAwait(false);
            Put("jobs", id, $"{DateTime.Now:g} {name} 完成");
            return value;
        }
        catch (Exception e)
        {
            Put("jobs", id, $"{DateTime.Now:g} {name} {e.Message}");
            throw;
        }
        finally { job.Leave(); }
    }
}

public record Operation(DateTimeOffset Time, string Action, string Path, string Target,
    string Source, string Result, string? Hash, string? Batch, string? Identity = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SnapshotInfo? Snapshot = null);
