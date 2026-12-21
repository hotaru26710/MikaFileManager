using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static Mika.Core.UiText;

namespace Mika.Core;

internal sealed record FileRevision(string Id, long Length, long Modified, long Changed);
internal sealed record CopyReceipt(FileRevision Revision, byte[] Digest);
internal sealed record ReviewedFile(FileRevision Version, byte[] Digest, (string Name, byte[] Digest)[] Streams)
{
    internal bool SameContent(ReviewedFile other) =>
        Digest.AsSpan().SequenceEqual(other.Digest) && SameStreams(other.Streams);

    internal bool SameStreams((string Name, byte[] Digest)[] streams)
    {
        if (Streams.Length != streams.Length) return false;
        for (int i = 0; i < streams.Length; i++)
            if (streams[i].Name != Streams[i].Name || !streams[i].Digest.AsSpan().SequenceEqual(Streams[i].Digest))
                return false;
        return true;
    }
}
internal sealed record CopyReview(ReviewedFile Source, ReviewedFile Target);

public sealed partial class TransferJob
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct BasicInformation
    {
        public long Created, Accessed, Modified, Changed;
        public FileAttributes Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind,
        out BasicInformation data, int size);

    internal static BasicInformation ReadBasic(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 0, out BasicInformation info, Marshal.SizeOf<BasicInformation>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return info;
    }

    internal static FileRevision Revision(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 0, out BasicInformation info, Marshal.SizeOf<BasicInformation>()) ||
            TreeScan.Unsafe(info.Attributes) || (info.Attributes & FileAttributes.Directory) != 0)
            throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
        var file = FolderUsage.Inspect(handle);
        return new(file.Id, file.Bytes, info.Modified, info.Changed);
    }

    static CopyReceipt? CaptureCopy(SafeFileHandle published, byte[] digest)
    {
        try { return new(Revision(published), digest); }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
        {
            // The copy succeeded. A provider without reliable revision metadata cannot offer undo.
            System.Diagnostics.Trace.TraceWarning(error.Message);
            return null;
        }
    }

    // Timestamps (even ChangeTime) can stay identical after an in-place edit.
    // Bind approval to the contents of the default stream and all named streams.
    static (string Name, byte[] Digest)[] StreamDigests(string path, CancellationToken token,
        ManualResetEventSlim? running, List<FileStream>? held)
    {
        var names = NamedStreams(path);
        if (names.Length == 0) return [];
        var result = new (string, byte[])[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var stream = File.Open(path + names[i], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            try
            {
                held?.Add(stream);
                result[i] = (names[i], Digest(stream, token, running));
            }
            finally { if (held == null) stream.Dispose(); }
        }
        if (!names.SequenceEqual(NamedStreams(path))) throw new IOException(T("文件已变化，请重新对比。"));
        return result;
    }

    internal static ReviewedFile Snapshot(string path, FileStream input, FileRevision version, CancellationToken token,
        ManualResetEventSlim? running = null, List<FileStream>? held = null)
    {
        var digest = Digest(input, token, running);
        var streams = StreamDigests(path, token, running, held);
        if (Revision(input.SafeFileHandle) != version) throw new IOException(T("文件已变化，请重新对比。"));
        return new(version, digest, streams);
    }

    internal static ReviewedFile? ReviewFile(FileInfo file, CancellationToken token)
    {
        try
        {
            using var handle = OpenItem(file.FullName, 0x80000000, FileShare.Read);
            var revision = Revision(handle);
            using var input = new FileStream(handle, FileAccess.Read, 1);
            return revision.Length == file.Length && revision.Modified == file.LastWriteTimeUtc.ToFileTimeUtc()
                ? Snapshot(file.FullName, input, revision, token) : null;
        }
        catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or IOException)
        {
            // Keep the comparison readable even if this provider cannot authorize a replacement.
            return null;
        }
    }

    IOException ChangedSinceReview()
    {
        RetryBlocked = true;
        return new IOException(T("文件已变化，请重新对比。"));
    }

    ReviewedFile CheckReplacement(string path, CancellationToken token)
    {
        using var handle = OpenItem(path, 0x80000000, FileShare.Read);
        var target = Revision(handle);
        if (Spec.Review is { } review)
        {
            if (review.Target.Version != target) throw ChangedSinceReview();
            return review.Target;
        }
        using var input = new FileStream(handle, FileAccess.Read, 1);
        return Snapshot(path, input, target, token, Running);
    }

    // Retain the checked handles until the target is published or rolled back.
    internal void ReplaceChecked(SafeFileHandle temp, string path, ReviewedFile expected, ref bool published)
    {
        const uint delete = 0x10000, read = 0x80000000;
        using var original = OpenItem(path, delete | read, FileShare.Read);
        if (Revision(original) != expected.Version) throw ChangedSinceReview();
        if ((ReadBasic(original).Attributes & FileAttributes.ReadOnly) != 0)
            throw new UnauthorizedAccessException(T("无法覆盖只读文件。"));
        using var input = new FileStream(original, FileAccess.Read, 1);
        List<FileStream> streams = [];
        try
        {
            var current = Snapshot(path, input, expected.Version, Cancellation.Token, Running, streams);
            if (!expected.SameContent(current)) throw ChangedSinceReview();
            Checkpoint(Cancellation.Token);
            if (Revision(original) != expected.Version ||
                !expected.Streams.Select(stream => stream.Name).SequenceEqual(NamedStreams(path)))
                throw ChangedSinceReview();
            CommitReplacement(original, temp, path, ref published);
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }
    }

    // Rename the checked object by handle. A new arrival at the destination name
    // must never be replaced. Keep the previous file if rollback cannot reclaim its name.
    void CommitReplacement(SafeFileHandle original, SafeFileHandle temp, string path, ref bool published)
    {
        var backup = Path.Combine(Path.GetDirectoryName(path)!, $".mika-{Guid.NewGuid():N}.bak");
        if (!FileRename.Try(original, backup, out int error)) throw new Win32Exception(error);
        try
        {
            if (!FileRename.Try(temp, path, out error)) throw new Win32Exception(error);
            published = true;
        }
        catch (Exception ex)
        {
            if (!FileRename.Try(original, path, out _))
            {
                RetryBlocked = true;
                throw new IOException(F("原文件已保留在 {0}", backup), ex);
            }
            throw;
        }
        try { MarkForDeletion(original); }
        catch (Win32Exception ex)
        {
            RetryBlocked = true;
            throw new IOException(F("原文件已保留在 {0}", backup), ex);
        }
    }
}
