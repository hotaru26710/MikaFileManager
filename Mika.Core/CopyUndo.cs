using System.Buffers;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Security.Cryptography;
using static Mika.Core.UiText;

namespace Mika.Core;

public sealed class PartialCopyUndoException(PathEdit removed, PathEdit remaining, Exception error)
    : IOException(error.Message, error)
{
    public PathEdit Removed { get; } = removed;
    public PathEdit Remaining { get; } = remaining;
}

public sealed partial class PathEdit
{
    public static PathEdit? CompletedCopies(IReadOnlyList<TransferJob> jobs)
    {
        if (jobs.Count is 0 or > 4096) return null;
        var edits = new List<Change>();
        foreach (var job in jobs)
        {
            if (job.Spec.Move) return null;
            if (job.State != "完成" && job.ResultPath == null && job.Done == 0) continue;
            // Never present an undo that would silently leave part of a published batch behind.
            if (job.State != "完成" || job.Receipt is not { } proof || job.ResultPath is not { } target ||
                job.Spec.DestinationId is not { } parent || job.Done != 1) return null;
            edits.Add(new(target, "", proof.Revision.Id, FolderUsage.DirectoryKey(parent), "", proof));
        }
        return edits.Count > 0 ? new(edits.ToArray()) : null;
    }

    public string[] CopyTargets => IsCopy ? changes.Select(item => item.Before).ToArray() : throw new InvalidOperationException();

    public Task UndoCopyAsync(nint owner, IProgress<int>? progress = null) =>
        UndoCopyAsync(owner, progress, null, default, null);

    public async Task UndoCopyAsync(nint owner, IProgress<int>? progress, IProgress<int>? verification,
        CancellationToken checkToken, Action? beforeRecycle)
    {
        var targets = CopyTargets;
        var guard = await Task.Run(() =>
        {
            ShellFiles.Validate(FileAction.Delete, targets, "");
            return new CopyGuard(this, verification, checkToken);
        }, checkToken);
        try
        {
            // Resume on the caller's dispatcher. Stop accepting cancellation before
            // the first destructive operation, keeping all checked handles open.
            checkToken.ThrowIfCancellationRequested();
            beforeRecycle?.Invoke();
            await ShellFiles.RecycleCopiesAsync(targets, guard, owner, progress).ConfigureAwait(false);
        }
        catch (Exception error) when (guard.Receipts.Completed > 0 && guard.Receipts.Completed < Count)
        {
            var removed = changes.Where(item => guard.Receipts.Contains(item.Id)).ToArray();
            if (removed.Length != guard.Receipts.Completed) throw;
            var remaining = changes.Where(item => !guard.Receipts.Contains(item.Id)).ToArray();
            throw new PartialCopyUndoException(new(removed), new(remaining), error);
        }
        finally { await Task.Run(guard.Dispose).ConfigureAwait(false); }
    }

    // Restoring from the Recycle Bin changes the NTFS change time, even for an
    // unmodified copy. Keep the original digest for the next undo.
    public PathEdit? RestoredCopies()
    {
        if (!IsCopy) throw new InvalidOperationException();
        try
        {
            var restored = new Change[changes.Length];
            for (int i = 0; i < changes.Length; i++)
            {
                var item = changes[i];
                using var handle = Open(item.Before, false);
                var revision = TransferJob.Revision(handle);
                if (item.Receipt!.Revision with { Changed = revision.Changed } != revision) return null;
                restored[i] = item with { Receipt = item.Receipt with { Revision = revision } };
            }
            return new(restored);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            System.Diagnostics.Trace.TraceWarning(error.Message);
            return null;
        }
    }

    internal sealed class CopyGuard : IDisposable
    {
        internal RecycleReceipts Receipts { get; } = new();
        readonly Dictionary<string, Change> targets = new(StringComparer.Ordinal);
        readonly List<IDisposable> held = [];

        internal CopyGuard(PathEdit edit, IProgress<int>? progress = null, CancellationToken token = default)
        {
            if (!edit.IsCopy) throw new InvalidOperationException();
            token.ThrowIfCancellationRequested();
            double total = edit.changes.Sum(c => (double)c.Receipt!.Revision.Length);
            var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(total, 4096, 256 * 1024));
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                double verifiedBytes = 0;
                long nextReport = 0;
                int previous = -1;
                var parents = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in edit.changes)
                {
                    token.ThrowIfCancellationRequested();
                    string path = item.Before;
                    targets.Add(path, item);
                    string parent = Path.GetDirectoryName(path)!;
                    if (parents.Add(parent))
                        held.Add(TransferJob.OpenItem(parent, 0, FileShare.ReadWrite));
                    const uint read = 0x80000000;
                    var handle = TransferJob.OpenItem(path, read, FileShare.Read | FileShare.Delete);
                    FileStream input;
                    try { input = new FileStream(handle, FileAccess.Read, 1); }
                    catch { handle.Dispose(); throw; }
                    held.Add(input);
                    Verify(item, handle);
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        int n = input.Read(buffer);
                        if (n == 0) break;
                        hash.AppendData(buffer, 0, n);
                        verifiedBytes += n;
                        if (progress != null && Environment.TickCount64 >= nextReport)
                        {
                            int percent = (int)Math.Min(99, 100 * verifiedBytes / Math.Max(total, 1));
                            if (percent > previous)
                            {
                                previous = percent;
                                progress.Report(percent);
                            }
                            nextReport = Environment.TickCount64 + 100;
                        }
                    }
                    if (!hash.GetHashAndReset().AsSpan().SequenceEqual(item.Receipt!.Digest))
                        throw Changed(path);
                }
                token.ThrowIfCancellationRequested();
                progress?.Report(100);
            }
            catch { Dispose(); throw; }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        static IOException Changed(string path) => new(F("副本已变化，已停止撤销：{0}", path));

        static void Verify(Change item, SafeFileHandle handle)
        {
            if (Parent(item.Before) != item.FromParent || TransferJob.Revision(handle) != item.Receipt!.Revision ||
                FolderUsage.Inspect(handle).Links != 1 || TransferJob.NamedStreams(item.Before).Length != 0)
                throw Changed(item.Before);
        }

        internal void BeforeDelete(string path)
        {
            if (!targets.TryGetValue(path, out var item)) throw Changed(path);
            using var file = Open(path, false);
            Verify(item, file);
        }

        public void Dispose()
        {
            for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose();
            held.Clear();
        }
    }
}
