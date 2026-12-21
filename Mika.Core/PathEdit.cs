using static Mika.Core.UiText;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Mika.Core;

// A reversible same-volume move. Keep the identity of both parents as well as the item.
// Replaying by handle avoids renaming a replacement dropped at the same path.
[SupportedOSPlatform("windows")]
public sealed partial class PathEdit
{
    sealed record Change(string Before, string After, string Id, string FromParent, string ToParent, CopyReceipt? Receipt = null);
    readonly Change[] changes;

    PathEdit(Change[] changes) => this.changes = changes;

    public int Count => changes.Length;
    public bool IsCopy => changes[0].Receipt != null;
    public bool IsDeletion => !IsCopy && changes[0].After.Length == 0;
    public string Source(bool redo) => IsCopy || redo ? changes[0].Before : changes[0].After;
    public string Target(bool redo) => !IsCopy && redo ? changes[0].After : changes[0].Before;
    public IEnumerable<string> Targets(bool redo) =>
        changes.Select(item => !IsCopy && redo ? item.After : item.Before);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    static SafeFileHandle Open(string path, bool rename)
    {
        if (TreeScan.Unsafe(File.GetAttributes(path))) throw new IOException(F("不能撤销链接或云占位符操作：{0}", path));
        const uint deleteAccess = 0x10000, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, rename ? deleteAccess : 0, FileShare.ReadWrite | FileShare.Delete, 0,
            FileMode.Open, backupSemantics | openReparsePoint, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    static string Parent(string path) => FolderUsage.DirectoryIdentity(Path.GetDirectoryName(path)!);

    internal static PathEdit Renamed(List<(string Before, string After, string Id)> items, string directoryId)
    {
        string parent = FolderUsage.DirectoryKey(directoryId);
        return new(items.Select(item => new Change(item.Before, item.After, item.Id, parent, parent)).ToArray());
    }

    public static PathEdit? Capture((string Before, string After)[] paths) => Capture(paths, false);

    public static PathEdit? CaptureMoves(string[] paths, string destination) =>
        Capture(paths.Select(path => (path, Path.Combine(destination, Path.GetFileName(path)))).ToArray(),
            deletion: false, allowCollision: true);

    // Keep the original identity and parent checks. The queue can choose a numbered
    // destination and can also skip individual items after the batch was captured.
    public PathEdit? CompletedMoves(IReadOnlyList<TransferJob> jobs)
    {
        if (IsCopy || IsDeletion || jobs.Count != changes.Length) return null;
        var applied = new List<Change>();
        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (job.State != "完成") continue;
            var item = changes[i];
            if (!job.Spec.Move || job.Spec.Source != item.Before || job.ResultPath is not { } target ||
                !string.Equals(Path.GetDirectoryName(target), Path.GetDirectoryName(item.After),
                    StringComparison.OrdinalIgnoreCase)) return null;
            applied.Add(item with { After = target });
        }
        if (applied.Count == 0) return null;
        var result = new PathEdit(applied.ToArray());
        return result.WasApplied() ? result : null;
    }

    internal static PathEdit Deleted(IEnumerable<(string Path, string Id, string Parent)> items) =>
        new(items.Select(item => new Change(item.Path, "", item.Id, item.Parent, "")).ToArray());

    public static PathEdit? CaptureDeletion(string[] paths) =>
        Capture(paths.Select(path => (path, "")).ToArray(), true);

    static PathEdit? Capture((string Before, string After)[] paths, bool deletion, bool allowCollision = false)
    {
        if (paths.Length is 0 or > 4096) return null;
        var items = new List<Change>();
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        string DirectoryId(string path)
        {
            var key = Path.GetDirectoryName(path)!;
            if (!parents.TryGetValue(key, out var id)) parents[key] = id = Parent(path);
            return id;
        }
        try
        {
            foreach (var (before, after) in paths)
            {
                if (!Path.IsPathFullyQualified(before) || Path.GetDirectoryName(before) == null) return null;
                if (!deletion && (before == after || !Path.IsPathFullyQualified(after) || Path.GetDirectoryName(after) == null ||
                    (!allowCollision && !CaseChange(before, after) && Path.Exists(after)) ||
                    !string.Equals(Path.GetPathRoot(before), Path.GetPathRoot(after),
                        StringComparison.OrdinalIgnoreCase))) return null;
                using var handle = Open(before, false);
                var info = FolderUsage.Inspect(handle);
                if (info.Links > 1) return null;
                items.Add(new(before, after, info.Id, DirectoryId(before), deletion ? "" : DirectoryId(after)));
            }
            return new(items.ToArray());
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            // History is optional. Failure to read identity must never prevent the original operation.
            return null;
        }
    }

    static bool CaseChange(string source, string target) =>
        source != target && source.Equals(target, StringComparison.OrdinalIgnoreCase);

    public bool WasApplied()
    {
        if (IsCopy) throw new InvalidOperationException();
        try
        {
            foreach (var item in changes)
            {
                if (CaseChange(item.Before, item.After))
                {
                    if (!LocalFiles.ExactName(item.After) || LocalFiles.ExactName(item.Before)) return false;
                }
                else if (Path.Exists(item.Before)) return false;
                if (IsDeletion) continue;
                using var file = Open(item.After, false);
                if (FolderUsage.Inspect(file).Id != item.Id) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException) { return false; }
    }

    public Entry[] MatchRecycled(Entry[] bin)
    {
        if (!IsDeletion && !IsCopy) throw new InvalidOperationException();
        var byPath = bin.Where(e => e.OriginalPath != null).ToLookup(e => e.OriginalPath!, StringComparer.OrdinalIgnoreCase);
        var matches = new List<Entry>();
        foreach (var item in changes)
        {
            if (Path.Exists(item.Before)) throw new IOException(F("目标已存在：{0}", item.Before));
            if (Parent(item.Before) != item.FromParent) throw new IOException(T("原目录已被替换。"));
            Entry? match = null;
            foreach (var row in byPath[item.Before])
            {
                try
                {
                    using var file = Open(row.Path, false);
                    if (FolderUsage.Inspect(file).Id == item.Id) { match = row; break; }
                }
                catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
                { continue; } // A different deletion of the same name may have expired.
            }
            if (match == null) throw new IOException(F("未在回收站中找到原项目：{0}", item.Before));
            matches.Add(match);
        }
        return matches.ToArray();
    }

    public void Replay(bool redo)
    {
        if (IsCopy || IsDeletion) throw new InvalidOperationException(T("请使用回收站还原。"));
        var handles = new List<(SafeFileHandle File, string Target)>();
        int completed = 0;
        try
        {
            foreach (var item in changes)
            {
                var source = redo ? item.Before : item.After;
                var target = redo ? item.After : item.Before;
                if (CaseChange(source, target) ? !LocalFiles.ExactName(source) || LocalFiles.ExactName(target) : Path.Exists(target))
                    throw new IOException(F("目标已存在：{0}", target));
                if (Parent(item.Before) != item.FromParent || Parent(item.After) != item.ToParent)
                    throw new IOException(T("所在文件夹已被替换。"));
                var handle = Open(source, true);
                handles.Add((handle, target));
                var info = FolderUsage.Inspect(handle);
                if (info.Id != item.Id || info.Links > 1) throw new IOException(F("原项目已被替换或链接：{0}", source));
            }
            foreach (var (file, target) in handles)
            {
                if (!FileRename.Try(file, target, out int error)) throw new Win32Exception(error);
                completed++;
            }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            throw new IOException(F("已处理 {0} / {1} 项。{2}", completed, Count, ex.Message), ex);
        }
        finally { foreach (var (file, _) in handles) file.Dispose(); }
    }
}

internal static class FileRename
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, int length);

    // FILE_RENAME_INFO with ReplaceIfExists=false and a null RootDirectory.
    public static bool Try(SafeFileHandle file, string target, out int error)
    {
        var name = Encoding.Unicode.GetBytes(target);
        int lengthOffset = 2 * IntPtr.Size;
        var data = new byte[lengthOffset + sizeof(int) + name.Length + 2];
        BitConverter.TryWriteBytes(data.AsSpan(lengthOffset), name.Length);
        name.CopyTo(data, lengthOffset + sizeof(int));
        bool renamed = SetFileInformationByHandle(file, 3, data, data.Length);
        error = renamed ? 0 : Marshal.GetLastWin32Error();
        return renamed;
    }
}
