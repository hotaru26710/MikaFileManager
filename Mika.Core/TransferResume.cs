using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mika.Core;

public sealed record ResumePoint(Guid Id, long Length, long Modified)
{
    public string? SourceId { get; init; }
    public string? PartialId { get; init; }

    public static ResumePoint Capture(string path)
    {
        using var source = TransferJob.OpenItem(Path.GetFullPath(path));
        var file = TransferJob.Revision(source);
        return new(Guid.NewGuid(), file.Length, DateTime.FromFileTimeUtc(file.Modified).Ticks) { SourceId = file.Id };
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

    static string CheckPartial(SafeFileHandle handle, string path, ResumePoint point)
    {
        var attributes = ReadBasic(handle).Attributes;
        var file = FolderUsage.Inspect(handle);
        if (TreeScan.Unsafe(attributes) ||
            (attributes & (FileAttributes.Directory | FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0 ||
            file.Links != 1 || file.Bytes > point.Length || point.PartialId != null && point.PartialId != file.Id)
            throw new IOException("临时文件不满足续传条件");
        RequirePlainStream(path);
        return file.Id;
    }

    void VerifyPrefix(FileStream source, FileStream partial, byte[] buffer, CancellationToken token)
    {
        if (partial.Length == 0) return;
        var check = new byte[buffer.Length];
        while (partial.Position < partial.Length)
        {
            Checkpoint(token);
            int n = (int)Math.Min(buffer.Length, partial.Length - partial.Position);
            partial.ReadExactly(check.AsSpan(0, n));
            source.ReadExactly(buffer.AsSpan(0, n));
            if (!check.AsSpan(0, n).SequenceEqual(buffer.AsSpan(0, n))) throw new IOException("已有数据校验不一致");
        }
    }

    void CopyResumable(FileInfo file, string original, string path, ResumePoint point, CancellationToken token,
        PlatformStore.TransferHistory? history)
    {
        const uint read = 0x80000000, write = 0x40000000, delete = 0x10000, openReparsePoint = 0x00200000;
        using var input = OpenItem(file.FullName, read, FileShare.Read);
        VerifySource(input);
        var attributes = ReadBasic(input).Attributes;
        if (point.Id == Guid.Empty || !file.FullName.Equals(Path.GetFullPath(Spec.Source), StringComparison.OrdinalIgnoreCase) ||
            Spec.Conflict != Conflict.KeepBoth || TreeScan.Unsafe(attributes) ||
            (attributes & (FileAttributes.Directory | FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0)
            throw new IOException("续传仅支持单个普通文件并保留两份");
        var revision = Revision(input);
        if (revision.Length != point.Length || DateTime.FromFileTimeUtc(revision.Modified).Ticks != point.Modified ||
            point.SourceId != null && revision.Id != point.SourceId)
            throw new IOException("源文件已变化，未恢复任务");
        RequirePlainStream(file.FullName);
        using var source = new FileStream(input, FileAccess.Read, 1);
        var directory = Path.GetDirectoryName(path)!;
        var partial = point.Partial(directory);
        var buffer = new byte[(int)Math.Clamp(source.Length, 4096, 256 * 1024)];
        if (point.PartialId == null && File.Exists(partial))
        {
            // A matching prefix alone is not proof of ownership. Validate legacy
            // data read-only, then restart with a fresh, exclusively created file.
            using var old = OpenItem(partial, read, FileShare.Read);
            CheckPartial(old, partial, point);
            using var previous = new FileStream(old, FileAccess.Read, 1);
            VerifyPrefix(source, previous, buffer, token);
            source.Position = 0;
            point = point with { Id = Guid.NewGuid() };
            partial = point.Partial(directory);
        }
        Checkpoint(token);
        if (partial.Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("临时文件不可用");
        using var output = CreateFileW(partial, read | write | delete, FileShare.None, 0,
            point.PartialId == null ? FileMode.CreateNew : FileMode.Open, openReparsePoint, 0);
        if (output.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        string identity = CheckPartial(output, partial, point);
        point = point with { SourceId = revision.Id, PartialId = identity };
        Spec = Spec with { Resume = point };
        using var dest = new FileStream(output, FileAccess.ReadWrite, 1);
        VerifyPrefix(source, dest, buffer, token);
        long start = Bytes = dest.Length;
        var timer = Stopwatch.StartNew();
        for (int n; (n = source.Read(buffer)) > 0;)
        {
            Checkpoint(token);
            dest.Write(buffer, 0, n);
            Bytes += n;
            while (Spec.LimitMiB > 0 && timer.Elapsed.TotalSeconds < (Bytes - start) / (1048576d * Spec.LimitMiB))
                if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
        }
        dest.Flush(true);
        dest.Position = source.Position = 0;
        var digest = VerifiedDigest(source, dest, token) ?? throw new IOException("续传完整性校验失败");
        if (Revision(input) != revision) throw new IOException("源文件已变化，未恢复任务");
        RequirePlainStream(file.FullName);
        CheckPartial(output, partial, point);
        File.SetLastWriteTimeUtc(output, new(point.Modified, DateTimeKind.Utc));
        ResultPath = PublishNew(output, original, path, token) ?? throw new IOException("临时文件不可用");
        Receipt = CaptureCopy(output, digest);
        LogPublication(history, "续传", Spec.Source, ResultPath);
        Done++;
    }
}
