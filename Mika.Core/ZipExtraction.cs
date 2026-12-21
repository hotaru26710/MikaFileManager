using System.Buffers;
using System.ComponentModel;
using System.IO.Compression;
using Microsoft.Win32.SafeHandles;
using static Mika.Core.UiText;

namespace Mika.Core;

public static partial class ExplorerFiles
{
    const string ZoneStream = ":Zone.Identifier:$DATA";

    static FileStream? OpenZone(string path)
    {
        try { return File.Open(path + ZoneStream, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return null; }
    }

    sealed record ZipMember(string Name, ZipArchiveEntry? File);

    static IOException UnsafeMember() => new(T("压缩包包含不安全的路径。"));

    // Resolve both Windows and Unix separators before creating anything. Never let
    // an entry reinterpret a file as a parent directory, or alias another file.
    static List<ZipMember> PlanZip(ZipArchive zip, long remaining, long zoneLength, CancellationToken token)
    {
        var names = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        List<ZipMember> plan = [];
        var budget = new ZipBudget();
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            string name = entry.FullName;
            int kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if (name.Length == 0 || name[0] is '/' or '\\' || kind is not (0 or 0x4000 or 0x8000) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0) throw UnsafeMember();
            bool folder = name[^1] is '/' or '\\';
            if (folder && (entry.Length != 0 || entry.Crc32 != 0) ||
                !folder && (kind == 0x4000 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0))
                throw UnsafeMember();
            if (entry.Length < 0 || entry.Length > remaining) throw new IOException(T("磁盘空间不足。"));
            remaining -= entry.Length;
            if (!folder)
            {
                if (zoneLength > remaining) throw new IOException(T("磁盘空间不足。"));
                remaining -= zoneLength;
            }
            var parts = name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            ZipBudget.CheckDepth(parts.Length);
            string relative = "";
            for (int i = 0; i < parts.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                string part = parts[i];
                bool directory = i + 1 < parts.Length || folder;
                if (part == "." && directory) continue;
                if (!LocalFiles.ValidName(part)) throw UnsafeMember();
                relative = Path.Combine(relative, part);
                if (names.TryGetValue(relative, out var wasDirectory))
                {
                    if (!directory || !wasDirectory) throw UnsafeMember();
                    continue;
                }
                budget.Add(relative);
                names.Add(relative, directory);
                plan.Add(new(relative, directory ? null : entry));
            }
        }
        return plan;
    }

    public static Task<string> ExtractAsync(string archive, string name, CancellationToken token = default,
        IProgress<ArchiveProgress>? progress = null) =>
        Task.Run(() => Extract(archive, name, token, progress), token);

    static string Extract(string archive, string name, CancellationToken token, IProgress<ArchiveProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        var folder = Path.GetDirectoryName(archive)!;
        var path = Destination(folder, name);
        TreeScan.CheckDirectory(folder);
        using var parent = TransferJob.OpenItem(folder, 0, FileShare.ReadWrite);
        if (Path.Exists(path)) throw new IOException(T("同名项目已存在，请换一个名称。"));
        using var file = TransferJob.OpenItem(archive, 0x80000000, FileShare.Read);
        if (TreeScan.Unsafe(TransferJob.ReadBasic(file).Attributes)) throw UnsafeMember();
        using var input = new FileStream(file, FileAccess.Read, 65536);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        using var zone = OpenZone(archive);
        var plan = PlanZip(zip, new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace, zone?.Length ?? 0, token);
        token.ThrowIfCancellationRequested();
        var meter = new ArchiveMeter(progress);
        using var temp = new ZipStaging(folder, zone, token, meter);
        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            foreach (var member in plan)
            {
                token.ThrowIfCancellationRequested();
                if (member.File == null) temp.AddFolder(member.Name);
                else temp.Extract(member.Name, member.File, buffer, token);
                meter.Item();
            }
            meter.Verify();
            temp.Publish(path, token);
        }
        catch (Exception error)
        {
            temp.Cleanup(error);
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        return path;
    }

    internal sealed class ZipStaging : IDisposable
    {
        sealed record Written(string Id, byte[]? Digest = null);
        readonly Dictionary<string, Written> written = new(StringComparer.OrdinalIgnoreCase);
        readonly List<string> created = [];
        readonly SafeFileHandle root;
        readonly Stream? zone;
        readonly ArchiveMeter? meter;
        readonly byte[]? zoneDigest;
        internal string DirectoryPath { get; }

        internal ZipStaging(string parent, Stream? zone = null, CancellationToken token = default, ArchiveMeter? meter = null)
        {
            this.meter = meter;
            this.zone = zone;
            if (zone != null) zoneDigest = TransferJob.Digest(zone, token);
            string name = $".mika-{Guid.NewGuid():N}.part";
            DirectoryPath = Path.Combine(parent, name);
            LocalFiles.CreateDirectoryExclusive(parent, name);
            try
            {
                root = TransferJob.PinDirectory(DirectoryPath);
                written.Add(DirectoryPath, new(FolderUsage.Inspect(root).Id));
            }
            catch (Exception error)
            {
                root?.Dispose();
                throw new IOException(F("未能清理全部临时项目，请检查：{0}", DirectoryPath), error);
            }
        }

        SafeFileHandle? HoldParent(string path)
        {
            string parent = Path.GetDirectoryName(path)!;
            if (parent == DirectoryPath) return null;
            if (!written.TryGetValue(parent, out var stamp) || stamp.Digest != null) throw UnsafeMember();
            var handle = TransferJob.PinDirectory(parent);
            try
            {
                if (TransferJob.ReadBasic(handle).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    FolderUsage.TryIdentity(handle) != stamp.Id) throw UnsafeMember();
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        internal void AddFolder(string relative)
        {
            string path = Path.Combine(DirectoryPath, relative);
            using var parent = HoldParent(path);
            LocalFiles.CreateDirectoryExclusive(Path.GetDirectoryName(path)!, Path.GetFileName(path));
            using var handle = TransferJob.PinDirectory(path);
            written.Add(path, new(FolderUsage.Inspect(handle).Id));
            created.Add(path);
        }

        internal void Extract(string relative, ZipArchiveEntry entry, byte[] buffer, CancellationToken token)
        {
            string path = Path.Combine(DirectoryPath, relative);
            using var parent = HoldParent(path);
            using var input = entry.Open();
            using var output = TransferJob.CreateTemporary(path);
            FileStream? mark = null;
            try
            {
                var digest = CopyMember(input, output, entry.FullName, entry.Length, entry.Crc32, buffer, meter, token);
                output.Flush();
                // Retain the archive's Windows security zone for each regular file.
                // No archive member is allowed to specify a stream name itself.
                if (zone != null)
                {
                    zone.Position = 0;
                    mark = File.Open(path + ZoneStream, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
                    int read;
                    while ((read = zone.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        mark.Write(buffer, 0, read);
                    }
                }
                File.SetLastWriteTimeUtc(output.SafeFileHandle, entry.LastWriteTime.UtcDateTime);
                written.Add(path, new(FolderUsage.Inspect(output.SafeFileHandle).Id, digest));
                created.Add(path);
            }
            catch
            {
                var streams = TransferJob.NamedStreams(path);
                if (FolderUsage.Inspect(output.SafeFileHandle).Links == 1 &&
                    (mark == null ? streams.Length == 0 : streams is [ZoneStream]))
                    TransferJob.DiscardTemporary(output.SafeFileHandle);
                throw;
            }
            finally { mark?.Dispose(); }
        }

        void VerifyFile(string path, Written stamp, bool remove, CancellationToken token, ArchiveMeter? progress = null)
        {
            const uint read = 0x80000000, delete = 0x10000;
            using var handle = TransferJob.OpenItem(path, remove ? read | delete : read, FileShare.Read);
            var file = FolderUsage.Inspect(handle);
            if (file.Id != stamp.Id || file.Links != 1 || TreeScan.Unsafe(TransferJob.ReadBasic(handle).Attributes))
                throw UnsafeMember();
            var streams = TransferJob.NamedStreams(path);
            if (zoneDigest == null ? streams.Length != 0 : streams is not [ZoneStream]) throw UnsafeMember();
            using var mark = zoneDigest == null ? null :
                File.Open(path + ZoneStream, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (mark != null && !TransferJob.Digest(mark, token).AsSpan().SequenceEqual(zoneDigest))
                throw UnsafeMember();
            using var input = new FileStream(handle, FileAccess.Read, 1);
            if (!TransferJob.Digest(input, token, progress: progress == null ? null : progress.Bytes).AsSpan().SequenceEqual(stamp.Digest)) throw UnsafeMember();
            if (remove) TransferJob.DiscardTemporary(handle);
        }

        void VerifyTree(CancellationToken token, ArchiveMeter? progress)
        {
            int seen = 0;
            foreach (var (path, stamp) in written)
            {
                token.ThrowIfCancellationRequested();
                if (stamp.Digest != null) continue;
                TreeScan.CheckDirectory(path);
                if (TransferJob.Identity(path) != stamp.Id) throw UnsafeMember();
                TransferJob.RequireNoDirectoryStreams(path);
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                {
                    token.ThrowIfCancellationRequested();
                    if (!written.TryGetValue(child, out var known)) throw UnsafeMember();
                    if (known.Digest != null) VerifyFile(child, known, false, token, progress);
                    progress?.Item();
                    seen++;
                }
            }
            if (seen != created.Count) throw UnsafeMember();
            progress?.Report(true);
        }

        internal void Publish(string target, CancellationToken token)
        {
            for (int attempt = 0; ; attempt++)
            {
                // A short-lived reader of a child can block the directory rename.
                // Revalidate the entire tree after every wait without double-counting progress.
                VerifyTree(token, attempt == 0 ? meter : null);
                token.ThrowIfCancellationRequested();
                if (FileRename.Try(root, target, out int error)) return;
                if (attempt >= 2 || error is not (5 or 32 or 33) || Path.Exists(target))
                {
                    var cause = new Win32Exception(error);
                    throw new IOException(cause.Message, cause);
                }
                if (token.WaitHandle.WaitOne(attempt == 0 ? 30 : 90)) token.ThrowIfCancellationRequested();
            }
        }

        // Roll back our own files, never a recursive delete of a path that
        // another program can populate. Directories are removed only if empty.
        internal void Cleanup(Exception reason)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                string path = created[i];
                var stamp = written[path];
                try
                {
                    using var parent = HoldParent(path);
                    if (stamp.Digest == null)
                    {
                        using var directory = TransferJob.PinDirectory(path);
                        if (FolderUsage.TryIdentity(directory) != stamp.Id) continue;
                        TransferJob.RequireNoDirectoryStreams(path);
                        TransferJob.MarkForDeletion(directory);
                    }
                    else VerifyFile(path, stamp, true, CancellationToken.None);
                }
                catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning(error.Message);
                }
            }
            try
            {
                TransferJob.RequireNoDirectoryStreams(DirectoryPath);
                TransferJob.MarkForDeletion(root);
            }
            catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
            {
                throw new IOException(F("未能清理全部临时项目，请检查：{0}", DirectoryPath),
                    new AggregateException(reason, error));
            }
        }

        public void Dispose() => root.Dispose();
    }
}
