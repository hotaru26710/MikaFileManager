using Microsoft.Data.Sqlite;

namespace Mika.Core;

public sealed class Catalog(string database, string root, string[] excluded) : IDisposable
{
    readonly object gate = new();
    readonly HashSet<string> dirty = new(StringComparer.OrdinalIgnoreCase);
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

    bool Excluded(string path) => path.StartsWith(database, StringComparison.OrdinalIgnoreCase) ||
        excluded.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.TrimEndingDirectorySeparator(p) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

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
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS items(path TEXT PRIMARY KEY,name TEXT,folder INTEGER,bytes INTEGER,modified INTEGER,created INTEGER);
            CREATE VIRTUAL TABLE IF NOT EXISTS names USING fts5(name, tokenize='trigram', content='items', content_rowid='rowid');
            CREATE TRIGGER IF NOT EXISTS add_name AFTER INSERT ON items BEGIN
                INSERT INTO names(rowid,name) VALUES(new.rowid,new.name);
            END;
            CREATE TRIGGER IF NOT EXISTS remove_name AFTER DELETE ON items BEGIN
                INSERT INTO names(names,rowid,name) VALUES('delete',old.rowid,old.name);
            END;
            """;
        cmd.ExecuteNonQuery();
        string[] changes;
        bool full;
        lock (gate)
        {
            full = rebuild || watcher == null;
            rebuild = false;
            changes = dirty.ToArray();
            dirty.Clear();
        }
        try
        {
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR REPLACE INTO items VALUES($p,$n,$f,$b,$m,$c)";
            foreach (var key in new[] { "$p","$n","$f","$b","$m","$c" }) insert.Parameters.AddWithValue(key, "");
            int count = 0;
            void Put(FileSystemInfo info)
            {
                Running.Wait(token);
                insert.Parameters[0].Value = info.FullName;
                insert.Parameters[1].Value = info.Name;
                insert.Parameters[2].Value = info is DirectoryInfo;
                insert.Parameters[3].Value = info is FileInfo f ? f.Length : DBNull.Value;
                insert.Parameters[4].Value = info.LastWriteTime.Ticks;
                insert.Parameters[5].Value = info.CreationTime.Ticks;
                insert.ExecuteNonQuery();
                if (++count % 1000 == 0) progress?.Invoke(count);
            }
            if (full)
            {
                cmd.CommandText = "PRAGMA quick_check(1)";
                if (!Equals(cmd.ExecuteScalar(), "ok")) throw new InvalidDataException("索引损坏，请关闭程序并移走缓存数据库");
                cmd.CommandText = """
                    DROP TRIGGER remove_name;
                    DELETE FROM items;
                    INSERT INTO names(names) VALUES('delete-all');
                    CREATE TRIGGER remove_name AFTER DELETE ON items BEGIN
                        INSERT INTO names(names,rowid,name) VALUES('delete',old.rowid,old.name);
                    END;
                    """;
                cmd.ExecuteNonQuery();
                Skipped = 0;
                foreach (var item in TreeScan.Walk(root, token, _ => Skipped++, Excluded)) Put(item);
            }
            else foreach (var path in changes)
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
                Put(item);
                if (item is DirectoryInfo)
                    foreach (var child in TreeScan.Walk(path, token, _ => Skipped++, Excluded)) Put(child);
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

    public static bool Visible(string path)
    {
        try
        {
            var parent = Path.GetDirectoryName(path)!;
            TreeScan.CheckDirectory(parent);
            return Directory.EnumerateFileSystemEntries(parent, Path.GetFileName(path)).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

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
        while (rows.Read())
        {
            PlatformJob.Checkpoint(token);
            var path = rows.GetString(0);
            var item = new Entry(path, rows.GetBoolean(1), path, new(rows.GetInt64(3)),
                rows.IsDBNull(2) ? null : rows.GetInt64(2));
            if (item.Folder && totals != null && totals.TryGetValue(path, out var total))
                item = item with { Bytes = total.Bytes, Detail = $"索引估算 · {total.Files} 文件 · {total.Directories} 子目录，硬链接可能重复" };
            if (match(item, new(rows.GetInt64(4))) && Visible(path)) yield return item;
        }
    }

    public void Dispose()
    {
        watcher?.Dispose();
        Running.Dispose();
    }
}
