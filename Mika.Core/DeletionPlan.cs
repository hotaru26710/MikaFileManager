using System.ComponentModel;
using System.Runtime.Versioning;
using static Mika.Core.UiText;

namespace Mika.Core;

// Keep only IDs returned for this operation. They are checked against the
// original paths and current Recycle Bin again when Ctrl+Z or Ctrl+Y is used.
internal sealed class RecycleReceipts
{
    readonly HashSet<string> ids = new(StringComparer.Ordinal);
    internal int Completed { get; set; }

    internal void Record(string path)
    {
        if (TransferJob.Identity(path) is { } id) ids.Add(id);
    }

    internal bool Contains(string id) => ids.Contains(id);
}

// An approval belongs to the selected objects, never to their future namesakes.
// Do not hold handles while the user is reading the confirmation.
[SupportedOSPlatform("windows")]
public sealed class DeletionPlan
{
    sealed record Stamp(string Id, string Parent, long Created, long Modified, long Changed,
        long Bytes, uint Links, FileAttributes Attributes);

    readonly Dictionary<string, Stamp> items = new(StringComparer.OrdinalIgnoreCase);
    internal RecycleReceipts Receipts { get; } = new();
    internal string[] Paths { get; }
    internal Entry[]? Recycled { get; }

    internal bool Permanent { get; }
    public int Count => items.Count;
    public int Completed => Receipts.Completed;

    public static DeletionPlan Capture(Entry[] selection, bool permanent = false, CancellationToken token = default,
        IProgress<int>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var rows = (Entry[])selection.Clone();
        return new(rows.Select(row => row.Path).ToArray(), permanent, rows, token, progress);
    }

    internal DeletionPlan(string[] paths, bool permanent, Entry[]? selection = null, CancellationToken token = default,
        IProgress<int>? progress = null)
    {
        ShellFiles.Validate(FileAction.Delete, paths, "");
        Paths = paths;
        if (selection?[0].OriginalPath != null) Recycled = selection;
        Permanent = permanent || Recycled != null;
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        var folders = new Stack<string>();
        long nextProgress = Environment.TickCount64 + 100;
        void Add(string path, Entry? row)
        {
            token.ThrowIfCancellationRequested();
            var stamp = Inspect(path, Parent(path, parents));
            if (!items.TryAdd(path, stamp)) throw Changed(path);
            bool directory = stamp.Attributes.HasFlag(FileAttributes.Directory);
            if (Permanent && directory && !TreeScan.Unsafe(stamp.Attributes))
            {
                folders.Push(path);
                parents[path] = FolderUsage.DirectoryKey(stamp.Id);
            }
            if (progress != null && Environment.TickCount64 >= nextProgress)
            {
                progress.Report(items.Count);
                nextProgress = Environment.TickCount64 + 120;
            }
            if (row == null) return;
            if ((row.OriginalPath != null) != (Recycled != null)) throw Changed(path);
            // Recycle Bin timestamps and names come from shell properties, not the physical entry.
            if (Recycled != null) return;
            // NTFS can return the directory entry's cached timestamp even in a
            // fresh listing. Use the handle stamp for the review and all later checks.
            if (row.Folder != directory || !directory &&
                (row.Bytes.HasValue && row.Bytes.Value != stamp.Bytes ||
                 row.Modified.HasValue && row.Modified.Value.ToFileTimeUtc() != stamp.Modified))
                throw Changed(path);
        }
        for (int i = 0; i < paths.Length; i++) Add(paths[i], selection?[i]);
        // Permanent removal can report every descendant through PreDeleteItem.
        // Bind those callbacks to the tree observed before the confirmation.
        while (folders.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            TreeScan.CheckDirectory(folder);
            foreach (var child in Directory.EnumerateFileSystemEntries(folder)) Add(child, null);
        }
    }

    static string Parent(string path, Dictionary<string, string> parents)
    {
        var folder = Path.GetDirectoryName(path)!;
        if (!parents.TryGetValue(folder, out string? id))
            parents[folder] = id = FolderUsage.DirectoryIdentity(folder);
        return id;
    }

    static IOException Changed(string path) => new(F("项目已变化，已停止删除：{0}", path));

    static Stamp Inspect(string path, string parent)
    {
        try
        {
            using var file = TransferJob.OpenItem(path, 0x80);
            var info = FolderUsage.Inspect(file, out var id);
            var basic = TransferJob.ReadBasic(file);
            if (id == Guid.Empty) throw Changed(path);
            return new(info.Id, parent, basic.Created, basic.Modified, basic.Changed,
                info.Bytes, info.Links, basic.Attributes);
        }
        catch (Win32Exception ex)
        {
            string message = ex.NativeErrorCode is 2 or 3 ? F("项目已变化，已停止删除：{0}", path)
                : $"{path} · {ex.Message}";
            throw new IOException(message, ex);
        }
    }

    internal void VerifyAll() => VerifyAll(default);

    internal void VerifyAll(CancellationToken token)
    {
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, expected) in items)
        {
            token.ThrowIfCancellationRequested();
            if (Inspect(path, Parent(path, parents)) != expected) throw Changed(path);
            if (!Permanent || !expected.Attributes.HasFlag(FileAttributes.Directory) ||
                TreeScan.Unsafe(expected.Attributes)) continue;
            // A new child can have the same parent timestamp on coarse-grained volumes.
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                token.ThrowIfCancellationRequested();
                if (!items.ContainsKey(child)) throw Changed(child);
            }
        }
    }

    internal void BeforeDelete(string path)
    {
        if (!items.TryGetValue(path, out var expected)) throw Changed(path);
        var actual = Inspect(path, FolderUsage.DirectoryIdentity(Path.GetDirectoryName(path)!));
        if (actual == expected) return;
        // Shell may have removed a child before reporting the containing folder.
        if (Permanent && expected.Attributes.HasFlag(FileAttributes.Directory) && actual.Id == expected.Id &&
            actual.Parent == expected.Parent && actual.Attributes == expected.Attributes && actual.Created == expected.Created)
            return;
        throw Changed(path);
    }

    public PathEdit? CompletedHistory()
    {
        if (Permanent || Completed == 0 || Paths.Length > 4096) return null;
        // A missing source alone is not evidence that this operation recycled it.
        var applied = Completed == Paths.Length ? Paths :
            Paths.Where(path => Receipts.Contains(items[path].Id)).ToArray();
        if (applied.Length != Completed ||
            applied.Any(path => items[path].Links > 1 || TreeScan.Unsafe(items[path].Attributes))) return null;
        return PathEdit.Deleted(applied.Select(path => (path, items[path].Id, items[path].Parent)));
    }
}
