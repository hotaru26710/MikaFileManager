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

    public static FolderUsage Read(string root, bool allocated, CancellationToken token)
    {
        long bytes = 0, files = 0, folders = 0;
        int skipped = 0;
        HashSet<FileId> seen = [];
        foreach (var child in TreeScan.Walk(root, token, _ => skipped++))
        {
            if (child is DirectoryInfo) { folders++; continue; }
            try
            {
                using var handle = File.OpenHandle(child.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandleEx(handle, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()))
                {
                    skipped++;
                    continue;
                }
                files++;
                if (info.Links > 1)
                {
                    if (!GetFileInformationByHandleEx(handle, 18, out FileId id, Marshal.SizeOf<FileId>()))
                    {
                        skipped++;
                        continue;
                    }
                    if (!seen.Add(id)) continue;
                }
                bytes += allocated ? info.Allocation : info.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        }
        return new(bytes, files, folders, skipped);
    }
}
