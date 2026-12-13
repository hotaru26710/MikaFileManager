using Microsoft.Data.Sqlite;

namespace Mika.Core;

public record Node(long Id, long Parent, string Name, bool Folder, bool Deleted);
public record Checkpoint(long Journal, long Next);

public class VolumeIndex
{
    public Entry[] Search(string directory, string query)
    {
        var drive = new DriveInfo(directory);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new IOException("全盘搜索仅支持本地 NTFS 固定磁盘");
        using var volume = new NtfsVolume(drive.Name);
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mika");
        Directory.CreateDirectory(folder);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folder, drive.Name[0] + ".db")
        }.ToString());
        db.Open();
        Sync(db, volume.End, volume.First, volume.Read);
        return Find(db, drive.Name, query).Where(e => Catalog.Visible(e.Path)).ToArray();
    }

    public static void Sync(SqliteConnection db, Checkpoint end, long first, Func<long?, IEnumerable<Node>> read)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS files(id INTEGER PRIMARY KEY,parent INTEGER,name TEXT,folder INTEGER);
            CREATE TABLE IF NOT EXISTS cursor(journal INTEGER,next INTEGER);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT next FROM cursor WHERE journal=$j AND next BETWEEN $first AND $end";
        cmd.Parameters.AddWithValue("$j", end.Journal);
        cmd.Parameters.AddWithValue("$first", first);
        cmd.Parameters.AddWithValue("$end", end.Next);
        var start = cmd.ExecuteScalar() as long?;
        cmd.CommandText = (start == null ? "DELETE FROM files;" : "") +
            "DELETE FROM cursor; INSERT INTO cursor VALUES($j,$end)";
        cmd.ExecuteNonQuery();

        using var put = db.CreateCommand();
        put.Transaction = tx;
        put.CommandText = "INSERT OR REPLACE INTO files VALUES($id,$parent,$name,$folder)";
        var id = put.Parameters.Add("$id", SqliteType.Integer);
        var parent = put.Parameters.Add("$parent", SqliteType.Integer);
        var name = put.Parameters.Add("$name", SqliteType.Text);
        var folder = put.Parameters.Add("$folder", SqliteType.Integer);
        using var remove = db.CreateCommand();
        remove.Transaction = tx;
        remove.CommandText = "DELETE FROM files WHERE id=$id";
        var key = remove.Parameters.Add("$id", SqliteType.Integer);
        foreach (var node in read(start))
        {
            if (node.Deleted)
            {
                key.Value = node.Id;
                remove.ExecuteNonQuery();
                continue;
            }
            id.Value = node.Id;
            parent.Value = node.Parent;
            name.Value = node.Name;
            folder.Value = node.Folder;
            put.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static Entry[] Find(SqliteConnection db, string root, string query)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE paths(id,parent,path,folder,depth) AS (
              SELECT id,parent,name,folder,0 FROM files WHERE name LIKE $q ESCAPE '\'
              UNION ALL
              SELECT p.id,f.parent,f.name || '\' || p.path,p.folder,p.depth+1
              FROM paths p JOIN files f ON f.id=p.parent
              WHERE (p.parent & 281474976710655)<>5 AND p.depth<256
            )
            SELECT path,folder FROM paths WHERE (parent & 281474976710655)=5 LIMIT 200
            """;
        cmd.Parameters.AddWithValue("$q", "%" + query.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%");
        using var rows = cmd.ExecuteReader();
        var results = new List<Entry>();
        while (rows.Read())
        {
            var path = Path.Combine(root, rows.GetString(0));
            results.Add(new(path, rows.GetBoolean(1), path));
        }
        return results.ToArray();
    }
}
