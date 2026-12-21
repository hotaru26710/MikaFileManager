using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Mika.Core;

public enum Conflict { KeepBoth, Skip, Replace, Newer, Ask }
public sealed class TransferConflictException(string path) : IOException(path);
public record TransferSpec(string Source, string Destination, bool Move, Conflict Conflict, bool Verify, int LimitMiB, ResumePoint? Resume = null)
{
    // An overwrite approval is valid only in the current process.
    internal CopyReview? Review { get; init; }
    public string? SourceId { get; init; }
    public string? DestinationId { get; init; }
}

public sealed partial class TransferJob(TransferSpec spec)
{
    internal PlatformStore? Store { get; init; } = PlatformStore.Current;
    public TransferSpec Spec { get; private set; } = spec;

    public void ResolveConflict(Conflict choice)
    {
        if (State is not ("等待选择" or "排队") || Spec.Conflict != Conflict.Ask || choice is not (Conflict.KeepBoth or Conflict.Skip))
            throw new InvalidOperationException("冲突处理无效");
        Spec = Spec with { Conflict = choice };
        Bytes = Total = 0;
        State = "排队";
    }

    public readonly CancellationTokenSource Cancellation = new();
    public readonly ManualResetEventSlim Running = new(true);
    public string? ResultPath { get; private set; }
    internal CopyReceipt? Receipt { get; private set; }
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
        if (Spec.Move) throw new InvalidOperationException("复制任务不能移除源项目");
        Run();
    }

    public void Run() => Run(null);

    public void Run(PlatformStore.TransferHistory? sharedHistory)
    {
        if (sharedHistory != null && sharedHistory.Store != Store)
            throw new ArgumentException(nameof(sharedHistory));
        if (preparationError != null) throw preparationError;
        var token = Cancellation.Token;
        token.ThrowIfCancellationRequested();
        Running.Wait(token);
        if (!Enum.IsDefined(Spec.Conflict) || !Path.IsPathFullyQualified(Spec.Source) ||
            !Path.IsPathFullyQualified(Spec.Destination)) throw new IOException("传输参数无效");
        if (Spec.Move && (Spec.Resume != null || Spec.Conflict is not (Conflict.KeepBoth or Conflict.Skip or Conflict.Ask)))
            throw new IOException("移动不能覆盖已有项目");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Spec.Source));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Spec.Destination));
        TreeScan.CheckDirectory(target);
        TreeScan.CheckDirectory(Path.GetDirectoryName(root) ?? throw new IOException("不支持根目录"));
        var directory = Directory.Exists(root);
        if (directory && Spec.Review != null) throw ChangedSinceReview();
        if (directory && Spec.Resume != null) throw new IOException("文件夹请关闭续传");
        if (directory && (target.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("目标位于源目录内部");
        FileSystemInfo source = directory ? new DirectoryInfo(root) : new FileInfo(root);
        if (!source.Exists) throw new FileNotFoundException("找不到源项目", root);
        if (TreeScan.Unsafe(source)) throw new IOException("不支持链接或云占位符");
        using var destinationFolder = OpenItem(target, 0, FileShare.ReadWrite);
        VerifyEndpoints(root, destinationFolder);
        Current = root;
        var destination = Path.Combine(target, source.Name);
        if (Spec.Move && destination.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException(UiText.T("所选项目已在此文件夹中，未移动。请粘贴到其他文件夹。"));
        if (Spec.Conflict == Conflict.Ask && Path.Exists(destination)) throw new TransferConflictException(destination);
        if (Path.Exists(destination) && Spec.Conflict == Conflict.Skip)
        {
            Skipped++;
            return;
        }
        if (Spec.Move && TryMove(source, destination, token, sharedHistory)) return;
        if (directory && destination.Equals(root, StringComparison.OrdinalIgnoreCase) && Spec.Conflict != Conflict.KeepBoth)
            throw new IOException("不能覆盖自身");
        if (directory)
        {
            CopyTree(root, destination, token, sharedHistory);
            return;
        }
        Count = 1;
        Total = ((FileInfo)source).Length;
        CopyFile((FileInfo)source, destination, token, sharedHistory, child: false);
    }

    void CopyFile(FileInfo file, string path, CancellationToken token, PlatformStore.TransferHistory? history, bool child, string? plannedId = null)
    {
        try { CopyOne(file, path, token, history, plannedId); }
        catch (TransferConflictException) when (!child) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            RecordFailedFile(file.FullName, Path.GetDirectoryName(path)!, child, plannedId);
            Errors.Add(file.FullName + " · " + ex.Message);
        }
    }

    // Hints last only for this batch. A candidate is never a reservation:
    // another process may still create it before the no-replace rename.
    Dictionary<(string Path, bool Directory), int>? suffixes;

    string Unique(string path, CancellationToken token, bool directory = false) =>
        NumberedPath(path, token, directory, suffixes ??= [], Running);

    internal static string NumberedPath(string path, CancellationToken token, bool directory = false,
        Dictionary<(string Path, bool Directory), int>? counters = null, ManualResetEventSlim? running = null)
    {
        var parent = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        int dot = directory ? -1 : name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var extension = dot > 0 ? name[dot..] : "";
        counters ??= [];
        var key = (path, directory);
        while (true)
        {
            PlatformJob.Checkpoint(token);
            running?.Wait(token);
            int number;
            lock (counters)
            {
                number = counters.TryGetValue(key, out int last) ? checked(last + 1) : 2;
                counters[key] = number;
            }
            var suffix = $" ({number})";
            int room = 255 - suffix.Length - extension.Length;
            if (stem.Length > room)
            {
                // Keep the extension intact and never split an emoji or combining sequence.
                int cut = Array.FindLast(System.Globalization.StringInfo.ParseCombiningCharacters(stem), i => i <= room);
                if (cut == 0) throw new PathTooLongException(UiText.T("无法在保留扩展名的同时添加编号。请先缩短文件名。"));
                stem = stem[..cut];
            }
            var candidate = Path.Combine(parent, stem + suffix + extension);
            if (!Path.Exists(candidate)) return candidate;
        }
    }

    internal static byte[] Digest(Stream stream, CancellationToken token, ManualResetEventSlim? running = null,
        Action<int>? progress = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Clamp(stream.Length, 4096, 1048576));
        try
        {
            while (true)
            {
                PlatformJob.Checkpoint(token);
                running?.Wait(token);
                int read = stream.Read(buffer);
                if (read == 0) return hash.GetHashAndReset();
                hash.AppendData(buffer, 0, read);
                progress?.Invoke(read);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    bool EqualDigest(Stream source, Stream copy, CancellationToken token) => VerifiedDigest(source, copy, token) != null;

    byte[]? VerifiedDigest(Stream source, Stream copy, CancellationToken token)
    {
        if (source.Length < 1048576)
        {
            var digest = Digest(source, token, Running);
            return digest.AsSpan().SequenceEqual(Digest(copy, token, Running)) ? digest : null;
        }
        var left = Task.Run(() => Digest(source, token, Running));
        var right = Task.Run(() => Digest(copy, token, Running));
        Task.WhenAll(left, right).GetAwaiter().GetResult();
        return left.Result.AsSpan().SequenceEqual(right.Result) ? left.Result : null;
    }

    void LogPublication(PlatformStore.TransferHistory? history, string action, string source, string target)
    {
        try
        {
            if (history != null) history.Record(action, source, target);
            else Store?.Log(action, source, target, "传输", "成功");
        }
        catch
        {
            RetryBlocked = true;
            throw;
        }
    }

    void CopyOne(FileInfo file, string path, CancellationToken token, PlatformStore.TransferHistory? history, string? plannedId)
    {
        file.Refresh();
        if (TreeScan.Unsafe(file)) throw new IOException("文件已变成链接或占位符");
        var original = path;
        bool replace = Path.Exists(path);
        if (replace)
        {
            if (Spec.Conflict == Conflict.Ask) throw new TransferConflictException(path);
            if (Spec.Conflict == Conflict.Skip ||
                Spec.Conflict == Conflict.Newer && File.GetLastWriteTimeUtc(path) >= file.LastWriteTimeUtc)
            {
                Skipped++;
                return;
            }
            if (Spec.Conflict == Conflict.KeepBoth) { path = Unique(path, token); replace = false; }
            else if (Directory.Exists(path) || path.Equals(file.FullName, StringComparison.OrdinalIgnoreCase) || TreeScan.Unsafe(new FileInfo(path)))
                throw new IOException("不能覆盖自身或链接");
        }
        if (!replace && Spec.Review != null) throw ChangedSinceReview();
        var approved = replace ? CheckReplacement(path, token) : null;
        if (Spec.Resume != null)
        {
            CopyResumable(file, original, path, Spec.Resume, token, history);
            return;
        }
        if (Spec.Move) RequireMovable(file);
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".mika-{Guid.NewGuid():N}.part");
        using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
            Spec.Move ? FileShare.Read | FileShare.Delete : FileShare.Read, 1, FileOptions.SequentialScan);
        if (file.FullName.Equals(Spec.Source, StringComparison.OrdinalIgnoreCase))
            VerifySource(input.SafeFileHandle);
        if (plannedId != null && FolderUsage.TryIdentity(input.SafeFileHandle) != plannedId)
        {
            RetryBlocked = true;
            throw new IOException(UiText.F("原项目已被替换或链接：{0}", file.FullName));
        }
        if (Spec.Review is { } review && Revision(input.SafeFileHandle) != review.Source.Version)
            throw ChangedSinceReview();
        var streams = Spec.Move ? NamedStreams(file.FullName) : [];
        var start = Bytes;
        long expected = input.Length;
        var clock = Stopwatch.StartNew();
        bool observed = false, additionalStreams = false;
        string? temporaryId = null;
        uint Report(long total, long bytes, long size, long part, uint number, uint reason, nint src, nint dest, nint ctx)
        {
            if (number > 1) additionalStreams = true;
            if (!observed && dest != 0 && dest != -1)
            {
                // CopyFileEx owns this handle. Capture the identity before it releases it.
                observed = true;
                using var destination = new SafeFileHandle(dest, ownsHandle: false);
                temporaryId = FolderUsage.TryIdentity(destination);
            }
            if (total > expected)
            {
                Total += total - expected; // CopyFileEx can include additional named streams.
                expected = total;
            }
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
            if (temporaryId != null) DiscardIncomplete(temp, temporaryId);
            token.ThrowIfCancellationRequested();
            throw new Win32Exception(error);
        }
        using (var output = OpenTemporary(temp, temporaryId))
        {
            bool published = false;
            try
            {
                byte[]? digest = null;
                if (input.Length != output.Length || !Spec.Move && (Spec.Verify || Spec.Review != null) &&
                    (digest = VerifiedDigest(input, output, token)) == null)
                    throw new IOException("完整性校验失败");
                token.ThrowIfCancellationRequested();
                if (Spec.Move && !streams.SequenceEqual(NamedStreams(file.FullName)))
                    throw new IOException("备用数据流已变化，已保留源文件");
                if (streams.Length > 0 && !streams.SequenceEqual(NamedStreams(temp)))
                    throw new IOException("目标文件的备用数据流不完整");
                if (approved != null)
                {
                    List<FileStream> held = [];
                    try
                    {
                        if (Spec.Review is { Source: var source } &&
                            (!source.Digest.AsSpan().SequenceEqual(digest) ||
                             !source.SameStreams(StreamDigests(file.FullName, token, Running, held)) ||
                             !source.SameStreams(StreamDigests(temp, token, Running, held))))
                            throw ChangedSinceReview();
                        if (Store != null) new Versions(Store).Protect(path, token: token);
                        token.ThrowIfCancellationRequested();
                        ReplaceChecked(output.SafeFileHandle, path, approved, ref published);
                    }
                    finally { foreach (var stream in held) stream.Dispose(); }
                }
                else
                {
                    var result = PublishNew(output.SafeFileHandle, original, path, token);
                    if (result == null) return;
                    published = true;
                    path = result;
                    if (digest != null && !additionalStreams && temporaryId != null && Spec.DestinationId != null &&
                        file.FullName.Equals(Spec.Source, StringComparison.OrdinalIgnoreCase))
                        Receipt = CaptureCopy(output.SafeFileHandle, digest);
                }
            }
            finally
            {
                if (!published) DiscardTemporary(output.SafeFileHandle);
            }
        }
        if (file.FullName.Equals(Spec.Source, StringComparison.OrdinalIgnoreCase)) ResultPath = path;
        try
        {
            if (Spec.Move) RemoveVerifiedSource(file, input, path, streams, token);
            Bytes = start + expected;
            Done++;
            string action = Spec.Move ? "移动" : replace ? "覆盖" : "复制";
            LogPublication(history, action, file.FullName, path);
        }
        catch
        {
            // The destination is already published. Replaying could create an extra copy.
            RetryBlocked = true;
            throw;
        }
    }

    string? PublishNew(SafeFileHandle output, string original, string path, CancellationToken token)
    {
        while (true)
        {
            Checkpoint(token);
            if (FileRename.Try(output, path, out int error)) return path;
            if (!Path.Exists(path)) throw new Win32Exception(error);
            if (Spec.Conflict == Conflict.Ask) throw new TransferConflictException(path);
            if (Spec.Conflict == Conflict.Skip) { Skipped++; return null; }
            if (Spec.Conflict != Conflict.KeepBoth) throw new Win32Exception(error);
            path = Unique(original, token);
        }
    }

    static FileStream OpenTemporary(string path, string? expectedId)
    {
        const uint read = 0x80000000, delete = 0x10000, openReparsePoint = 0x00200000, sequential = 0x08000000;
        var handle = CreateFileW(path, read | delete, FileShare.Read, 0, FileMode.Open, openReparsePoint | sequential, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            IOException Unverified() => new(UiText.F("无法核对临时文件，已保留：{0}", path));
            if (!GetFileInformationByHandleEx(handle, 0, out BasicInformation basic, Marshal.SizeOf<BasicInformation>()) ||
                TreeScan.Unsafe(basic.Attributes) || (basic.Attributes & FileAttributes.Directory) != 0)
                throw Unverified();
            if (expectedId != null)
            {
                var file = FolderUsage.Inspect(handle);
                if (file.Id != expectedId || file.Links != 1) throw Unverified();
            }
            else if (FolderUsage.TryIdentity(handle) != null) throw Unverified();
            return new FileStream(handle, FileAccess.Read, 1);
        }
        catch { handle.Dispose(); throw; }
    }

    // CopyFileEx normally removes canceled output. Do not delete another file if
    // the temporary name has already been reused by the time we inspect it.
    internal static void DiscardIncomplete(string path, string expectedId)
    {
        FileStream output;
        try { output = OpenTemporary(path, expectedId); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return; }
        using (output) DiscardTemporary(output.SafeFileHandle);
    }

    internal static FileStream CreateTemporary(string path)
    {
        const uint readWriteDelete = 0xc0010000, openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, readWriteDelete, FileShare.None, 0, FileMode.CreateNew, openReparsePoint, 0);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            throw new IOException(error.Message, error);
        }
        try { return new FileStream(handle, FileAccess.ReadWrite, 65536); }
        catch
        {
            using (handle) DiscardTemporary(handle);
            throw;
        }
    }

    internal static void CheckTemporary(FileStream file, string path)
    {
        if (FolderUsage.Inspect(file.SafeFileHandle).Links != 1 || NamedStreams(path).Length != 0)
            throw new IOException(UiText.T("文件副本校验失败。"));
    }

    internal static void DiscardTemporary(SafeFileHandle handle)
    {
        const int fileDispositionInfoEx = 21;
        int flags = 0x1 | 0x10; // DELETE | IGNORE_READONLY_ATTRIBUTE, only on our unpublished file.
        if (!SetFileInformationByHandle(handle, fileDispositionInfoEx, ref flags, sizeof(int)))
            MarkForDeletion(handle);
    }
}
