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
            string predicate = kind == "history" ? "kind='history' AND json_extract(data,'$.Action') <> '快照'" : "kind=$k";
            cmd.CommandText = $"""
                DELETE FROM records WHERE rowid IN (
                    SELECT rowid FROM records WHERE {predicate}
                    ORDER BY rowid DESC LIMIT -1 OFFSET COALESCE(
                        (SELECT CAST(data AS INTEGER) FROM records WHERE kind='limits' AND id=$k), 10000)
                )
                """;
            cmd.ExecuteNonQuery();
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
    string Source, string Result, string? Hash, string? Batch, string? Identity = null);
