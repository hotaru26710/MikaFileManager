using System.ComponentModel;
using System.IO.Enumeration;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Mika.Core;

public sealed record ItemDetails(FileAttributes Attributes, DateTime Created, DateTime Modified, DateTime Accessed,
    long Bytes, long Allocation, uint Links, string? Identity)
{
    public bool Folder => (Attributes & FileAttributes.Directory) != 0;
    public bool Restricted => TreeScan.Unsafe(Attributes);
}

public sealed record SelectionUsage(long Bytes, long Allocation, long Files, long Directories, int Skipped);

public record FolderUsage(long Bytes, long Files, long Directories, int Skipped)
{
    [StructLayout(LayoutKind.Sequential)]
    struct StandardInfo
    {
        public long Allocation, Length;
        public uint Links;
        public byte Deleted, Directory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out StandardInfo data, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileId data, int size);

    [StructLayout(LayoutKind.Sequential)]
    struct FileId { public ulong Volume; public Guid Id; }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string name,uint access, FileShare share,nint security,
        FileMode mode,uint flags,nint template);

    public static string DirectoryIdentity(string path)
    {
        TreeScan.CheckDirectory(path);
        using var handle = CreateFileW(path,0,FileShare.ReadWrite | FileShare.Delete,0,FileMode.Open,0x02000000,0);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle,18,out FileId id,Marshal.SizeOf<FileId>()))
            throw new IOException("此目录不支持可靠的文件标识");
        return DirectoryKey($"{id.Volume:X}-{id.Id:N}");
    }

    internal static string DirectoryKey(string id) => "dir:" + id;

    internal static string? TryIdentity(SafeFileHandle handle) =>
        GetFileInformationByHandleEx(handle, 18, out FileId id, Marshal.SizeOf<FileId>()) && id.Id != Guid.Empty
            ? $"{id.Volume:X}-{id.Id:N}" : null;

    public static (string Id, long Bytes, long Allocation, uint Links) Inspect(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Inspect(handle);
    }

    internal static (string Id, long Bytes, long Allocation, uint Links) Inspect(SafeFileHandle handle) =>
        Inspect(handle, out _);

    internal static (string Id, long Bytes, long Allocation, uint Links) Inspect(SafeFileHandle handle, out Guid fileId)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out FileId id, Marshal.SizeOf<FileId>()) ||
            !GetFileInformationByHandleEx(handle, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()))
            throw new IOException("无法取得文件标识或分配量");
        fileId = id.Id;
        return ($"{id.Volume:X}-{id.Id:N}", info.Length, info.Allocation, info.Links);
    }

    public static bool IsEmpty(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
                new DriveInfo(path).DriveType is not (DriveType.Fixed or DriveType.Removable)) return false;
            TreeScan.CheckDirectory(path);
            return !Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false; // Unknown folders keep the filled icon.
        }
    }

    public static ItemDetails Details(string path)
    {
        using var handle = TransferJob.OpenItem(path);
        var basic = TransferJob.ReadBasic(handle);
        if (!GetFileInformationByHandleEx(handle, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(basic.Attributes, DateTime.FromFileTime(basic.Created), DateTime.FromFileTime(basic.Modified),
            DateTime.FromFileTime(basic.Accessed), info.Length, info.Allocation, info.Links, TryIdentity(handle));
    }

    public static FolderUsage Read(string root, bool allocated, CancellationToken token)
    {
        TreeScan.CheckDirectory(root);
        var (totals, unique) = Scan([root], [], 0, token);
        return new(allocated ? totals.Allocation : unique, totals.Files, totals.Directories, totals.Skipped);
    }

    // The same item can appear as a search hit and below a selected folder. Count
    // each path once, and charge shared allocation once across the whole selection.
    public static SelectionUsage Measure(IReadOnlyList<string> paths, CancellationToken token)
    {
        HashSet<string> roots = new(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(nameof(paths));
            roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        }
        List<string> directories = [], files = [];
        int skipped = 0;
        string? checkedParent = null;
        foreach (var path in roots)
        {
            token.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(path);
            var ancestor = parent;
            while (ancestor != null && !roots.Contains(ancestor)) ancestor = Path.GetDirectoryName(ancestor);
            if (ancestor != null) continue;
            try
            {
                if (parent != null && parent != checkedParent)
                {
                    TreeScan.CheckDirectory(parent);
                    checkedParent = parent;
                }
                var attributes = File.GetAttributes(path);
                if (TreeScan.Unsafe(attributes)) skipped++;
                else if ((attributes & FileAttributes.Directory) != 0) directories.Add(path);
                else files.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        }
        return Scan(directories, files, skipped, token).Totals;
    }

    static (SelectionUsage Totals, long Unique) Scan(IEnumerable<string> directories, IEnumerable<string> selected,
        int skipped, CancellationToken token)
    {
        long bytes = 0, unique = 0, allocation = 0, files = 0, folders = 0;
        HashSet<FileId> seen = [];
        IEnumerable<string> Paths()
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 65536 };
            foreach (var file in selected) yield return file;
            Stack<string> pending = new(directories);
            while (pending.TryPop(out var path))
            {
                PlatformJob.Checkpoint(token);
                IEnumerator<(string Path, FileAttributes Attributes)> children;
                try
                {
                    if (TreeScan.Unsafe(File.GetAttributes(path))) { skipped++; continue; }
                    children = new FileSystemEnumerable<(string, FileAttributes)>(path,
                        (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Attributes), options).GetEnumerator();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; continue; }
                using (children)
                {
                    while (true)
                    {
                        PlatformJob.Checkpoint(token);
                        try { if (!children.MoveNext()) break; }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; break; }
                        var child = children.Current;
                        if (TreeScan.Unsafe(child.Attributes)) { skipped++; continue; }
                        if ((child.Attributes & FileAttributes.Directory) == 0) yield return child.Path;
                        else { folders++; pending.Push(child.Path); }
                    }
                }
            }
        }

        // Keep the single directory iterator bounded while overlapping file metadata reads.
        int failed = 0;
        void Count(string[] batch)
        {
            long length = 0, distinct = 0, allocated = 0;
            int count = 0, errors = 0;
            foreach (var path in batch)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    const uint genericRead = 0x80000000;
                    using var handle = TransferJob.OpenItem(path, genericRead);
                    if (!GetFileInformationByHandleEx(handle, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()) ||
                        info.Directory != 0 || TreeScan.Unsafe(TransferJob.ReadBasic(handle).Attributes))
                    {
                        errors++;
                        continue;
                    }
                    count++;
                    length += info.Length;
                    if (info.Links > 1)
                    {
                        if (!GetFileInformationByHandleEx(handle, 18, out FileId id, Marshal.SizeOf<FileId>()))
                        {
                            errors++;
                            continue;
                        }
                        lock (seen) if (!seen.Add(id)) continue;
                    }
                    distinct += info.Length;
                    allocated += info.Allocation;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { errors++; }
            }
            Interlocked.Add(ref bytes, length);
            Interlocked.Add(ref unique, distinct);
            Interlocked.Add(ref allocation, allocated);
            Interlocked.Add(ref files, count);
            Interlocked.Add(ref failed, errors);
        }

        using var batches = Paths().Chunk(32).GetEnumerator();
        if (batches.MoveNext())
        {
            var first = batches.Current;
            if (first.Length < 32) Count(first);
            else
            {
                IEnumerable<string[]> Remaining()
                {
                    yield return first;
                    while (batches.MoveNext()) yield return batches.Current;
                }
                Parallel.ForEach(Remaining(), new ParallelOptions
                {
                    CancellationToken = token, MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount)
                }, Count);
            }
        }
        return (new(bytes, allocation, files, folders, skipped + failed), unique);
    }
}
