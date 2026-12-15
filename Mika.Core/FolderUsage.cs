using System.IO.Enumeration;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Mika.Core;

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
        return $"dir:{id.Volume:X}-{id.Id:N}";
    }

    public static (string Id, long Bytes, long Allocation, uint Links) Inspect(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Inspect(handle);
    }

    internal static (string Id, long Bytes, long Allocation, uint Links) Inspect(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out FileId id, Marshal.SizeOf<FileId>()) ||
            !GetFileInformationByHandleEx(handle, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()))
            throw new IOException("无法取得文件标识或分配量");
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

    public static FolderUsage Read(string root, bool allocated, CancellationToken token)
    {
        long bytes = 0, files = 0, folders = 0;
        int skipped = 0;
        HashSet<FileId> seen = [];
        TreeScan.CheckDirectory(root);
        IEnumerable<string> Paths()
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 65536 };
            Stack<string> pending = new();
            pending.Push(root);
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
            long length = 0;
            int count = 0, errors = 0;
            foreach (var path in batch)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    if (!GetFileInformationByHandleEx(handle, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()))
                    {
                        errors++;
                        continue;
                    }
                    count++;
                    if (info.Links > 1)
                    {
                        if (!GetFileInformationByHandleEx(handle, 18, out FileId id, Marshal.SizeOf<FileId>()))
                        {
                            errors++;
                            continue;
                        }
                        lock (seen) if (!seen.Add(id)) continue;
                    }
                    length += allocated ? info.Allocation : info.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors++; }
            }
            Interlocked.Add(ref bytes, length);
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
        return new(bytes, files, folders, skipped + failed);
    }
}
