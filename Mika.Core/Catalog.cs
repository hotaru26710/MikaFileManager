using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Mika.Core;

public sealed class Catalog(string database, string root, string[] excluded) : IDisposable
{
    readonly object gate = new();
    readonly HashSet<string> dirty = new(StringComparer.OrdinalIgnoreCase);
    readonly (string Path, string Prefix)[] exclusions = excluded
        .Select(path => (path, Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar)).ToArray();
    FileSystemWatcher? watcher;
    bool rebuild = true;
    bool monitorFailed;
    public int Skipped { get; private set; }
    public ManualResetEventSlim Running { get; } = new(true);

    public void Invalidate(string path)
    {
        lock (gate)
        {
            if (rebuild) return;
            if (dirty.Count >= 10000) { dirty.Clear(); rebuild = true; }
            else dirty.Add(path);
        }
    }

    bool Excluded(string path)
    {
        if (path.StartsWith(database, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var rule in exclusions)
            if (path.Equals(rule.Path, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(rule.Prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        using var config = db.CreateCommand();
        config.CommandText = "PRAGMA recursive_triggers=ON";
        config.ExecuteNonQuery();
        return db;
    }

    public void Update(CancellationToken token, Action<int>? progress = null)
    {
        TreeScan.CheckDirectory(root);
        if (Excluded(root)) throw new IOException("搜索根目录已排除");
        lock (gate)
        {
            if (monitorFailed)
            {
                watcher?.Dispose();
                watcher = null;
                monitorFailed = false;
            }
        }
        if (watcher == null)
        {
            watcher = new(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.DirectoryName |
                NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Security };
            void Change(object sender, FileSystemEventArgs e)
            {
                if (!Excluded(e.FullPath)) Invalidate(e.FullPath);
            }
            watcher.Created += Change;
            watcher.Changed += Change;
            watcher.Deleted += Change;
            watcher.Renamed += (s, e) => { Invalidate(e.OldFullPath); Change(s, e); };
            watcher.Error += (_, _) => { lock (gate) { rebuild = true; monitorFailed = true; } };
            try { watcher.EnableRaisingEvents = true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                watcher.Dispose();
                watcher = null;
            }
        }
        string[] changes;
        bool full;
        lock (gate)
        {
            full = rebuild || watcher == null;
            rebuild = false;
            changes = dirty.ToArray();
            dirty.Clear();
        }
        using var db = Open();
        using (var tuning = db.CreateCommand())
        {
            tuning.CommandText = "PRAGMA page_size=16384; PRAGMA cache_size=-65536; PRAGMA temp_store=MEMORY;";
            tuning.ExecuteNonQuery();
        }
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS items(path TEXT PRIMARY KEY,name TEXT,folder INTEGER,bytes INTEGER,modified INTEGER,created INTEGER);
            CREATE VIRTUAL TABLE IF NOT EXISTS names USING fts5(name, tokenize='trigram', content='items', content_rowid='rowid');
            """;
        cmd.ExecuteNonQuery();
        if (full)
        {
            // Rebuild the trigram index in one pass instead of firing a trigger for every row.
            cmd.CommandText = "DROP TRIGGER IF EXISTS add_name; DROP TRIGGER IF EXISTS remove_name;";
            cmd.ExecuteNonQuery();
        }
        else
        {
            cmd.CommandText = """
                CREATE TRIGGER IF NOT EXISTS add_name AFTER INSERT ON items BEGIN
                    INSERT INTO names(rowid,name) VALUES(new.rowid,new.name);
                END;
                CREATE TRIGGER IF NOT EXISTS remove_name AFTER DELETE ON items BEGIN
                    INSERT INTO names(names,rowid,name) VALUES('delete',old.rowid,old.name);
                END;
                """;
            cmd.ExecuteNonQuery();
        }
        try
        {
            if (full)
            {
                cmd.CommandText = "PRAGMA quick_check(1)";
                if (!Equals(cmd.ExecuteScalar(), "ok")) throw new InvalidDataException("索引损坏，请关闭程序并移走缓存数据库");
                cmd.CommandText = """
                    DELETE FROM items;
                    INSERT INTO names(names) VALUES('delete-all');
                    """;
                cmd.ExecuteNonQuery();
                Skipped = 0;
                using (var writer = new RawInsert(db, Running, token, progress))
                    foreach (var item in CatalogScan.Walk(root, token, _ => Skipped++, Excluded)) writer.Write(item);
                PlatformJob.Checkpoint(token);
                cmd.CommandText = """
                    INSERT INTO names(names) VALUES('rebuild');
                    CREATE TRIGGER add_name AFTER INSERT ON items BEGIN
                        INSERT INTO names(rowid,name) VALUES(new.rowid,new.name);
                    END;
                    CREATE TRIGGER remove_name AFTER DELETE ON items BEGIN
                        INSERT INTO names(names,rowid,name) VALUES('delete',old.rowid,old.name);
                    END;
                    """;
                cmd.ExecuteNonQuery();
            }
            else
            {
                using var insert = db.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = "INSERT OR REPLACE INTO items VALUES($p,$n,$f,$b,$m,$c)";
                var p = insert.Parameters.Add("$p", SqliteType.Text);
                var n = insert.Parameters.Add("$n", SqliteType.Text);
                var f = insert.Parameters.Add("$f", SqliteType.Integer);
                var b = insert.Parameters.Add("$b", SqliteType.Integer);
                var m = insert.Parameters.Add("$m", SqliteType.Integer);
                var c = insert.Parameters.Add("$c", SqliteType.Integer);
                insert.Prepare();
                int count = 0;
                void Put(FileRecord info)
                {
                    Running.Wait(token);
                    p.Value = info.Path;
                    n.Value = info.Name;
                    f.Value = info.Folder ? 1 : 0;
                    b.Value = info.Bytes.HasValue ? info.Bytes.Value : DBNull.Value;
                    m.Value = info.Modified;
                    c.Value = info.Created;
                    insert.ExecuteNonQuery();
                    if (++count % 1000 == 0) progress?.Invoke(count);
                }
                foreach (var path in changes)
                {
                    PlatformJob.Checkpoint(token);
                    cmd.CommandText = "DELETE FROM items WHERE path=$p OR (path >= $lo AND path < $hi)";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$p", path);
                    cmd.Parameters.AddWithValue("$lo", path + "\\");
                    cmd.Parameters.AddWithValue("$hi", path + "]");
                    cmd.ExecuteNonQuery();
                    if (Excluded(path) || !Path.Exists(path)) continue;
                    TreeScan.CheckDirectory(Path.GetDirectoryName(path)!);
                    FileSystemInfo item = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
                    if (TreeScan.Unsafe(item)) continue;
                    Put(CatalogScan.From(item));
                    if (item is DirectoryInfo)
                        foreach (var child in CatalogScan.Walk(path, token, _ => Skipped++, Excluded)) Put(child);
                }
            }
            PlatformJob.Checkpoint(token);
            tx.Commit();
        }
        catch
        {
            lock (gate) rebuild = true;
            throw;
        }
    }

    sealed class RawInsert : IDisposable
    {
        readonly SqliteConnection connection;
        readonly ManualResetEventSlim running;
        readonly CancellationToken token;
        readonly Action<int>? progress;
        readonly sqlite3_stmt statement;
        int count;

        public RawInsert(SqliteConnection connection, ManualResetEventSlim running, CancellationToken token,
            Action<int>? progress)
        {
            this.connection = connection;
            this.running = running;
            this.token = token;
            this.progress = progress;
            int rc = raw.sqlite3_prepare_v2(connection.Handle,
                "INSERT INTO items VALUES(?1,?2,?3,?4,?5,?6)", out statement);
            if (rc != raw.SQLITE_OK) throw Failure(rc, "准备索引写入");
        }

        public void Write(FileRecord info)
        {
            running.Wait(token);
            raw.sqlite3_reset(statement);
            Check(raw.sqlite3_clear_bindings(statement), "清除索引参数");
            Check(raw.sqlite3_bind_text(statement, 1, info.Path), "写入索引路径");
            Check(raw.sqlite3_bind_text(statement, 2, info.Name), "写入索引名称");
            Check(raw.sqlite3_bind_int64(statement, 3, info.Folder ? 1 : 0), "写入索引类型");
            if (info.Bytes.HasValue)
                Check(raw.sqlite3_bind_int64(statement, 4, info.Bytes.Value), "写入索引大小");
            else
                Check(raw.sqlite3_bind_null(statement, 4), "写入索引大小");
            Check(raw.sqlite3_bind_int64(statement, 5, info.Modified), "写入索引时间");
            Check(raw.sqlite3_bind_int64(statement, 6, info.Created), "写入索引创建时间");
            int rc = raw.sqlite3_step(statement);
            if (rc != raw.SQLITE_DONE) throw Failure(rc, "写入索引条目");
            if (++count % 1000 == 0) progress?.Invoke(count);
        }

        SqliteException Failure(int rc, string action) =>
            new($"{action}失败：{raw.sqlite3_errmsg(connection.Handle).utf8_to_string()}", rc);

        void Check(int rc, string action)
        {
            if (rc != raw.SQLITE_OK) throw Failure(rc, action);
        }

        public void Dispose() => raw.sqlite3_finalize(statement);
    }

    static bool Visible(string path, HashSet<string>? verifiedParents)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (TreeScan.Unsafe(attributes)) return false;
            var parent = Path.GetDirectoryName(path);
            if (parent == null) return true;
            if (verifiedParents == null) TreeScan.CheckDirectory(parent);
            else if (!verifiedParents.Contains(parent))
            {
                TreeScan.CheckDirectory(parent);
                if (verifiedParents.Count < 256) verifiedParents.Add(parent);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool Visible(string path) => Visible(path, null);

    public Dictionary<string, FolderUsage> Totals(CancellationToken token)
    {
        var totals = new Dictionary<string, FolderUsage>(StringComparer.OrdinalIgnoreCase);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT path,folder,bytes FROM items ORDER BY path DESC";
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            PlatformJob.Checkpoint(token);
            var path = rows.GetString(0);
            var parent = Path.GetDirectoryName(path)!;
            var current = totals.GetValueOrDefault(parent) ?? new FolderUsage(0, 0, 0, Skipped);
            if (rows.GetBoolean(1))
            {
                var child = totals.GetValueOrDefault(path) ?? new FolderUsage(0, 0, 0, Skipped);
                totals[path] = child;
                totals[parent] = current with { Bytes = current.Bytes + child.Bytes, Files = current.Files + child.Files,
                    Directories = current.Directories + child.Directories + 1 };
            }
            else totals[parent] = current with { Bytes = current.Bytes + rows.GetInt64(2), Files = current.Files + 1 };
        }
        return totals;
    }

    public IEnumerable<Entry> Find(Func<Entry, DateTime, bool> match, CancellationToken token, string literal = "", Dictionary<string, FolderUsage>? totals = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        bool indexed = literal.EnumerateRunes().Take(3).Count() == 3;
        cmd.CommandText = "SELECT path,folder,bytes,modified,created FROM items" +
            (indexed ? " WHERE rowid IN (SELECT rowid FROM names WHERE names MATCH $q)" :
            literal.Length == 0 || !literal.All(char.IsAscii) ? "" : " WHERE instr(lower(name),lower($q))>0");
        cmd.Parameters.AddWithValue("$q", indexed ? "\"" + literal.Replace("\"", "\"\"") + "\"" : literal);
        using var rows = cmd.ExecuteReader();
        HashSet<string> verifiedParents = [];
        while (rows.Read())
        {
            PlatformJob.Checkpoint(token);
            var path = rows.GetString(0);
            var item = new Entry(path, rows.GetBoolean(1), path, new(rows.GetInt64(3)),
                rows.IsDBNull(2) ? null : rows.GetInt64(2));
            if (item.Folder && totals != null && totals.TryGetValue(path, out var total))
                item = item with { Bytes = total.Bytes, Detail = $"索引估算 · {total.Files} 文件 · {total.Directories} 子目录，硬链接可能重复" };
            if (match(item, new(rows.GetInt64(4))) && Visible(path, verifiedParents)) yield return item;
        }
    }

    public void Dispose()
    {
        watcher?.Dispose();
        Running.Dispose();
    }
}
