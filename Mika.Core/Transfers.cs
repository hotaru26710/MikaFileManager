using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Mika.Core;

public enum Conflict { KeepBoth, Skip, Replace, Newer }
public record TransferSpec(string Source, string Destination, bool Move, Conflict Conflict, bool Verify, int LimitMiB, ResumePoint? Resume = null);

public sealed partial class TransferJob(TransferSpec spec)
{
    public TransferSpec Spec { get; } = spec;
    public readonly CancellationTokenSource Cancellation = new();
    public readonly ManualResetEventSlim Running = new(true);
    public string State = "排队";
    public string Current = "";
    public long Bytes, Total;
    public int Done, Count, Skipped;
    public readonly Stopwatch Time = new();
    public readonly List<string> Errors = [];
    public readonly List<TransferSpec> FailedFiles = [];
    public override string ToString() => $"{Path.GetFileName(Spec.Source)} → {Spec.Destination}";

    delegate uint Progress(long total, long transferred, long streamSize, long streamTransferred,
        uint streamNumber, uint reason, nint source, nint destination, nint context);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CopyFileExW(string source, string destination, Progress progress, nint context, nint cancel, uint flags);

    public void Copy()
    {
        var token = Cancellation.Token;
        if (Spec.Move) throw new InvalidOperationException("移动使用系统文件操作");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Spec.Source));
        var target = Path.GetFullPath(Spec.Destination);
        TreeScan.CheckDirectory(target);
        TreeScan.CheckDirectory(Path.GetDirectoryName(root) ?? throw new IOException("不支持根目录"));
        var directory = Directory.Exists(root);
        if (directory && Spec.Resume != null) throw new IOException("文件夹请关闭续传");
        if (directory && (target.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("目标位于源目录内部");
        FileSystemInfo source = directory ? new DirectoryInfo(root) : new FileInfo(root);
        if (TreeScan.Unsafe(source)) throw new IOException("链接或占位符请使用系统操作");
        var destination = Path.Combine(target, source.Name);
        if (directory && Path.Exists(destination) && Spec.Conflict == Conflict.KeepBoth)
            destination = Unique(destination);
        if (directory && destination.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("不能覆盖自身");
        var entries = directory ? TreeScan.Walk(root, token, ex => throw ex).Prepend(source).ToArray() : [source];
        Total = entries.OfType<FileInfo>().Sum(f => f.Length);
        Count = entries.OfType<FileInfo>().Count();
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            Running.Wait(token);
            Current = item.FullName;
            var path = item == source ? destination : Path.Combine(destination, Path.GetRelativePath(root, item.FullName));
            TreeScan.CheckDirectory(Path.GetDirectoryName(path)!);
            if (item is DirectoryInfo)
            {
                Directory.CreateDirectory(path);
                TreeScan.CheckDirectory(path);
                continue;
            }
            try { CopyOne((FileInfo)item, path, token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                FailedFiles.Add(Spec with { Source = item.FullName, Destination = Path.GetDirectoryName(path)!, Conflict = Conflict.KeepBoth });
                Errors.Add(item.FullName + " · " + ex.Message);
            }
        }
    }

    static string Unique(string path)
    {
        var parent = Path.GetDirectoryName(path)!;
        for (int i = 2; ; i++)
        {
            var candidate = Path.Combine(parent, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
            if (!Path.Exists(candidate)) return candidate;
        }
    }

    byte[] Digest(Stream stream, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Running.Wait(token);
                int read = stream.Read(buffer);
                if (read == 0) return hash.GetHashAndReset();
                hash.AppendData(buffer, 0, read);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    void CopyOne(FileInfo file, string path, CancellationToken token)
    {
        file.Refresh();
        if (TreeScan.Unsafe(file)) throw new IOException("文件已变成链接或占位符");
        bool replace = File.Exists(path);
        if (replace)
        {
            if (Spec.Conflict == Conflict.Skip ||
                Spec.Conflict == Conflict.Newer && File.GetLastWriteTimeUtc(path) >= file.LastWriteTimeUtc)
            {
                Skipped++;
                return;
            }
            if (Spec.Conflict == Conflict.KeepBoth) { path = Unique(path); replace = false; }
            else if (path.Equals(file.FullName, StringComparison.OrdinalIgnoreCase) || TreeScan.Unsafe(new FileInfo(path)))
                throw new IOException("不能覆盖自身或链接");
        }
        if (Spec.Resume != null)
        {
            CopyResumable(file, path, Spec.Resume, token);
            return;
        }
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".mika-{Guid.NewGuid():N}.part");
        using var input = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        var start = Bytes;
        var clock = Stopwatch.StartNew();
        bool copied = false;
        try
        {
            uint Report(long total, long bytes, long size, long part, uint number, uint reason, nint src, nint dest, nint ctx)
            {
                Bytes = start + bytes;
                while (!token.IsCancellationRequested)
                {
                    if (!Running.Wait(100)) continue;
                    if (Spec.LimitMiB <= 0 || clock.Elapsed.TotalSeconds >= bytes / (Spec.LimitMiB * 1048576d)) return 0;
                    token.WaitHandle.WaitOne(20);
                }
                return 1;
            }
            if (!CopyFileExW(file.FullName, temp, Report, 0, 0, 1))
            {
                int error = Marshal.GetLastWin32Error();
                token.ThrowIfCancellationRequested();
                throw new Win32Exception(error);
            }
            copied = true;
            using (var output = File.OpenRead(temp))
            {
                if (input.Length != output.Length || Spec.Verify && !Digest(input, token).SequenceEqual(Digest(output, token)))
                    throw new IOException("完整性校验失败");
            }
            token.ThrowIfCancellationRequested();
            var store = PlatformStore.Current;
            if (replace && store != null) new Versions(store).Protect(path);
            File.Move(temp, path, replace);
            copied = false;
            Bytes = start + input.Length;
            Done++;
            store?.Log(replace ? "覆盖" : "复制", file.FullName, path, "传输", "成功");
        }
        finally
        {
            if (copied)
            {
                File.SetAttributes(temp, FileAttributes.Normal);
                File.Delete(temp);
            }
        }
    }
}
