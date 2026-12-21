using System.ComponentModel;
using static Mika.Core.UiText;

namespace Mika.Core;

public sealed partial class Versions
{
    internal string Blob(Operation op)
    {
        static bool Digest(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
        if (op.Action != "快照" || !Digest(op.Hash) || op.Snapshot != null && !Digest(op.Snapshot.Key))
            throw new IOException(T("无内容备份"));
        // Never take a writable path from stored history.
        return Path.Combine(Vault, op.Snapshot == null ? op.Hash! : "v2-" + op.Snapshot.Key);
    }

    static void CheckBlob(SnapshotFile file, Operation op)
    {
        if (file.Hash != op.Hash || op.Snapshot != null && op.Snapshot.Key != file.Key)
            throw new IOException(T("版本内容损坏"));
        file.CheckUnchanged();
    }

    void Expire(VersionPolicy policy, string incoming, CancellationToken token)
    {
        if (policy.RetentionDays == 0) return;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-policy.RetentionDays);
        foreach (var group in store.List<Operation>("history")
            .Where(o => o.Action == "快照" && o.Snapshot != null && o.Snapshot.Key != incoming)
            .GroupBy(o => o.Snapshot!.Key, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (group.Any(o => o.Time >= cutoff)) continue;
            string path;
            try
            {
                path = Blob(group.First());
                if (!File.Exists(path)) continue;
                using var file = new SnapshotFile(path, token, blob: true, delete: true);
                var known = group.FirstOrDefault(op => op.Snapshot!.BlobId == file.Revision.Id);
                if (known == null) continue;
                CheckBlob(file, known);
                file.Remove();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            {
                System.Diagnostics.Trace.TraceWarning(error.Message);
                continue;
            }
            store.Log("版本到期", path, "", "时光机", "备份已清理");
        }
    }

    static long Available(DirectoryInfo vault, long remaining, CancellationToken token)
    {
        foreach (var item in vault.EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            if (TreeScan.Unsafe(item)) throw new IOException(T("版本内容损坏"));
            TransferJob.NamedStreams(item.FullName, out long extra);
            remaining = checked(remaining - item.Length - extra);
            if (remaining < 0) throw new IOException(T("版本库容量不足"));
        }
        return remaining;
    }

    public string Save(string path, string source = "手动", string? batch = null, CancellationToken token = default) =>
        SaveBatch([path], source, batch, token)[0].Hash!;

    internal Operation[] SaveBatch(string[] paths, string source, string? batch, CancellationToken token,
        Action<int, int>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        if (paths.Length == 0) return [];
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            progress?.Invoke(0, paths.Length);
            var policy = Policy;
            TreeScan.CheckDirectory(store.Root);
            var vault = Directory.CreateDirectory(Vault);
            TreeScan.CheckDirectory(Vault);
            using var folder = TransferJob.OpenItem(Vault, 0, FileShare.ReadWrite);
            long? available = null;
            var records = new Operation[paths.Length];
            long next = 0;
            const int groupSize = 64;
            for (int start = 0; start < paths.Length; start += groupSize)
            {
                int completed = start, end = Math.Min(start + groupSize, paths.Length);
                try
                {
                    while (completed < end)
                    {
                        token.ThrowIfCancellationRequested();
                        var record = SaveOne(paths[completed], source, batch, vault, policy, completed == 0, ref available, token);
                        records[completed++] = record;
                        if (progress != null && (Environment.TickCount64 >= next || completed == paths.Length))
                        {
                            progress(completed, paths.Length);
                            next = Environment.TickCount64 + 125;
                        }
                    }
                }
                finally
                {
                    // Commit all published receipts even when the next item fails or is canceled.
                    store.LogSnapshots(records.AsSpan(start, completed - start));
                }
            }
            return records;
        }
    }

    Operation SaveOne(string input, string source, string? batch, DirectoryInfo vault, VersionPolicy policy,
        bool first, ref long? available, CancellationToken token)
    {
        string path = Path.GetFullPath(input);
        if (Inside(store.Root, path) || !LocalFiles.ValidName(Path.GetFileName(path)))
            throw new IOException(T("不可备份版本库本身"));
        using var file = new SnapshotFile(path, token);
        if (first) Expire(policy, file.Key, token);
        string blob = Path.Combine(Vault, "v2-" + file.Key);
        string id;
        if (File.Exists(blob))
        {
            using var existing = new SnapshotFile(blob, token, blob: true);
            if (existing.Key != file.Key) throw new IOException(T("版本内容损坏"));
            existing.CheckUnchanged();
            file.CheckUnchanged();
            id = existing.Revision.Id;
        }
        else
        {
            available ??= Available(vault, limit ?? policy.CapacityMiB * 1048576L, token);
            long bytes = file.Bytes;
            if (bytes > available) throw new IOException(T("版本库容量不足"));
            id = file.Publish(blob, file.Revision.Modified, token);
            available -= bytes;
        }
        return new(DateTimeOffset.UtcNow, "快照", path, blob, source, "已保存", file.Hash,
            batch, file.Revision.Id, new(file.Key, id, file.Revision.Modified));
    }

    internal void CheckBeforeDelete(Operation op)
    {
        if (op.Snapshot == null) throw new IOException(T("无内容备份"));
        using var saved = new SnapshotFile(Blob(op), default, blob: true);
        if (saved.Revision.Id != op.Snapshot.BlobId) throw new IOException(T("版本内容损坏"));
        CheckBlob(saved, op);
        using var source = new SnapshotFile(op.Path, default);
        if (source.Revision.Id != op.Identity || source.Key != op.Snapshot.Key)
            throw new IOException(F("项目已变化，已停止删除：{0}", op.Path));
        source.CheckUnchanged();
    }

    public string Verify(Operation op, CancellationToken token = default)
    {
        string path = Blob(op);
        using var file = new SnapshotFile(path, token, blob: true, legacy: op.Snapshot == null);
        CheckBlob(file, op);
        return path;
    }

    public void Restore(Operation op, string destination, CancellationToken token = default)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            destination = CheckDestination(destination);
            using var parent = TransferJob.OpenItem(Path.GetDirectoryName(destination)!, 0, FileShare.ReadWrite);
            using var file = new SnapshotFile(Blob(op), token, blob: true, legacy: op.Snapshot == null);
            CheckBlob(file, op);
            file.Publish(destination, op.Snapshot?.Modified ?? file.Revision.Modified, token);
            try { store.Log("恢复", op.Path, destination, "时光机", "成功", op.Hash, op.Batch); }
            catch (Exception error)
            {
                throw new IOException(F("文件已恢复，但未能记录操作：{0}", destination), error);
            }
        }
    }
}
