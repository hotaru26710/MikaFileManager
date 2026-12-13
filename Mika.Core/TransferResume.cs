using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mika.Core;

public sealed record ResumePoint(Guid Id, long Length, long Modified)
{
    public static ResumePoint Capture(string path)
    {
        var file = new FileInfo(path);
        return new(Guid.NewGuid(), file.Length, file.LastWriteTimeUtc.Ticks);
    }

    internal string Partial(string directory) => Path.Combine(directory, $".mika-{Id:N}.partial");
}

public sealed partial class TransferJob
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StreamData
    {
        public long Length;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint FindFirstStreamW(string path, int level, out StreamData data, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool FindNextStreamW(nint handle, out StreamData data);
    [DllImport("kernel32.dll")]
    static extern bool FindClose(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out StreamInfo info, int size);

    [StructLayout(LayoutKind.Sequential)]
    struct StreamInfo { public long Allocation, Length; public uint Links; public byte Deleted, Directory; }

    internal static void RequirePlainStream(string path)
    {
        var handle = FindFirstStreamW(path, 0, out var first, 0);
        if (handle == -1) throw new IOException("无法检查备用流，请关闭续传或使用系统复制");
        try
        {
            if (first.Name != "::$DATA" || FindNextStreamW(handle, out _) || Marshal.GetLastWin32Error() != 38)
                throw new IOException("续传仅支持无备用数据流的单文件，请使用默认复制");
        }
        finally { FindClose(handle); }
    }

    void CopyResumable(FileInfo file, string path, ResumePoint point, CancellationToken token)
    {
        if (point.Id == Guid.Empty || !file.FullName.Equals(Path.GetFullPath(Spec.Source), StringComparison.OrdinalIgnoreCase) ||
            Spec.Conflict != Conflict.KeepBoth || (file.Attributes & (FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0)
            throw new IOException("续传仅支持单个普通文件并保留两份");
        using var source = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length != point.Length || File.GetLastWriteTimeUtc(file.FullName).Ticks != point.Modified)
            throw new IOException("源文件已变化，未恢复任务");
        RequirePlainStream(file.FullName);
        var partial = point.Partial(Path.GetDirectoryName(path)!);
        bool exists = File.Exists(partial);
        if (exists && TreeScan.Unsafe(new FileInfo(partial))) throw new IOException("临时文件不可用");
        using (var dest = File.Open(partial, exists ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            if (!GetFileInformationByHandleEx(dest.SafeFileHandle, 1, out var info, Marshal.SizeOf<StreamInfo>()) ||
                info.Links != 1 || dest.Length > point.Length) throw new IOException("临时文件不满足续传条件");
            RequirePlainStream(partial);
            var buffer = new byte[256 * 1024];
            var check = new byte[buffer.Length];
            while (dest.Position < dest.Length)
            {
                Running.Wait(token);
                int n = (int)Math.Min(buffer.Length, dest.Length - dest.Position);
                dest.ReadExactly(check.AsSpan(0, n));
                source.ReadExactly(buffer.AsSpan(0, n));
                if (!check.AsSpan(0, n).SequenceEqual(buffer.AsSpan(0, n))) throw new IOException("已有数据校验不一致");
            }
            long start = Bytes = dest.Length;
            var timer = Stopwatch.StartNew();
            for (int read; (read = source.Read(buffer)) > 0;)
            {
                token.ThrowIfCancellationRequested();
                Running.Wait(token);
                dest.Write(buffer, 0, read);
                Bytes += read;
                while (Spec.LimitMiB > 0 && timer.Elapsed.TotalSeconds < (Bytes - start) / (1048576d * Spec.LimitMiB))
                    if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
            }
            dest.Flush(true);
            dest.Position = source.Position = 0;
            if (!Digest(source, token).SequenceEqual(Digest(dest, token))) throw new IOException("续传完整性校验失败");
        }
        token.ThrowIfCancellationRequested();
        File.SetLastWriteTimeUtc(partial, new(point.Modified, DateTimeKind.Utc));
        File.Move(partial, path, false);
        PlatformStore.Current?.Log("续传", Spec.Source, path, "传输", "成功");
        Done++;
    }
}
