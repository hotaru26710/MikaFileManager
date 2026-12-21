using Microsoft.Win32.SafeHandles;
using static Mika.Core.UiText;

namespace Mika.Core;

public enum FolderProtection { Unavailable, Off, On, Inherited }

public sealed record SavedVersion(Operation Record, long? Bytes)
{
    public string Name => Path.GetFileName(Record.Path);
    public string Details => $"{Record.Time.LocalDateTime:G} · " +
        (Bytes is long size ? VolumeInfo.Format(size) : T("副本不可用"));
}

public sealed record VersionPage(SavedVersion[] Items, long? Next, FolderProtection Protection);

public sealed class VersionHistory
{
    const int PageSize = 40;
    readonly PlatformStore store;
    readonly Versions versions;
    readonly string directory, directoryId;
    readonly string? file, fileId;

    public VersionHistory(PlatformStore store, Entry entry)
    {
        this.store = store;
        versions = new(store);
        if (!Path.IsPathFullyQualified(entry.Path) || entry.OriginalPath != null)
            throw new IOException(T("请选择本地磁盘上的具体文件夹。"));
        file = entry.Folder ? null : Path.GetFullPath(entry.Path);
        directory = Path.TrimEndingDirectorySeparator(LocalFiles.Scope(entry.Folder ? entry.Path : entry.Location, true));
        if (Versions.Inside(store.Root, directory)) throw new IOException(T("不可备份版本库本身"));
        TreeScan.CheckDirectory(directory);
        directoryId = TransferJob.Identity(directory) ?? throw Changed();
        if (file != null)
        {
            using var handle = TransferJob.OpenItem(file);
            var info = FolderUsage.Inspect(handle);
            var basic = TransferJob.ReadBasic(handle);
            if (TreeScan.Unsafe(basic.Attributes) || basic.Attributes.HasFlag(FileAttributes.Directory) ||
                entry.Bytes.HasValue && entry.Bytes != info.Bytes ||
                entry.Modified.HasValue && entry.Modified.Value.ToFileTimeUtc() != basic.Modified)
                throw Changed();
            fileId = info.Id;
        }
    }

    static IOException Changed() => new(T("项目已变化，请重新打开文件版本。"));

    SafeFileHandle HoldDirectory()
    {
        TreeScan.CheckDirectory(directory);
        var handle = TransferJob.OpenItem(directory, 0, FileShare.ReadWrite);
        if (FolderUsage.TryIdentity(handle) == directoryId) return handle;
        handle.Dispose();
        throw Changed();
    }

    static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    bool Contains(Operation op) => op.Action == "快照" && !string.IsNullOrEmpty(op.Path) && Path.IsPathFullyQualified(op.Path) &&
        Same(Path.GetDirectoryName(op.Path), directory) && (file == null || Same(op.Path, file)) &&
        LocalFiles.ValidName(Path.GetFileName(op.Path));

    FolderProtection Protection(string[] roots)
    {
        if (file != null) return FolderProtection.Unavailable;
        // Older settings may already protect a parent of the vault. Let the
        // user disable that policy, even where we would not offer to enable it.
        if (roots.Any(root => Same(Path.TrimEndingDirectorySeparator(root), directory))) return FolderProtection.On;
        if (roots.Any(root => Versions.Inside(root, directory))) return FolderProtection.Inherited;
        return Path.GetDirectoryName(directory) == null || Versions.Inside(directory, store.Root)
            ? FolderProtection.Unavailable : FolderProtection.Off;
    }

    public VersionPage Read(long before, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var parent = HoldDirectory();
        var protection = file == null ? Protection(store.List<string>("protected").ToArray()) : FolderProtection.Unavailable;
        List<SavedVersion> items = [];
        long cursor = before;
        foreach (var (row, op) in store.Snapshots(before, token))
        {
            if (!Contains(op)) continue;
            if (items.Count == PageSize) return new(items.ToArray(), cursor, protection);
            cursor = row;
            long? size = null;
            try
            {
                var blob = new FileInfo(versions.Blob(op));
                if (blob.Exists && !TreeScan.Unsafe(blob)) size = blob.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning(ex.Message);
            }
            items.Add(new(op, size));
        }
        return new(items.ToArray(), null, protection);
    }

    public void SetProtection(bool enabled, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var parent = HoldDirectory();
        var roots = store.List<string>("protected").ToArray();
        var state = Protection(roots);
        if (state is FolderProtection.Unavailable or FolderProtection.Inherited) throw Changed();
        if (enabled && state == FolderProtection.Off) store.Put("protected", directory, directory);
        else if (!enabled)
            foreach (string root in roots.Where(root => Same(Path.TrimEndingDirectorySeparator(root), directory)))
                store.Put<string?>("protected", root, null);
    }

    public void Save(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file == null) throw Changed();
        using var parent = HoldDirectory();
        using var handle = TransferJob.OpenItem(file, 0x80000000, FileShare.Read);
        if (FolderUsage.TryIdentity(handle) != fileId) throw Changed();
        versions.Save(file, token: token);
    }

    public string Restore(Operation op, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Contains(op)) throw Changed();
        using var parent = HoldDirectory();
        var target = Path.Combine(directory, Path.GetFileName(op.Path));
        if (Path.Exists(target)) target = TransferJob.NumberedPath(target, token);
        versions.Restore(op, target, token);
        return target;
    }
}
