using System.Buffers;
using System.ComponentModel;
using System.IO.Compression;
using static Mika.Core.UiText;

namespace Mika.Core;

public static partial class ExplorerFiles
{
    sealed record Packed(string Name, long Length, byte[]? Digest);

    public static Task<string> CompressAsync(string folder, string name, Entry[] selection,
        CancellationToken token = default, IProgress<ArchiveProgress>? progress = null) =>
        Task.Run(() => Compress(folder, name, selection, token, progress), token);

    static string Compress(string folder, string name, Entry[] selection, CancellationToken token,
        IProgress<ArchiveProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        var path = Destination(folder, name, ".zip");
        TreeScan.CheckDirectory(folder);
        using var parent = TransferJob.OpenItem(folder, 0, FileShare.ReadWrite);
        if (Path.Exists(path)) throw new IOException(T("同名项目已存在，请换一个名称。"));
        if (selection.Length == 0 || selection.Any(e => !folder.Equals(e.Location, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(T("请选择当前目录中的项目。"));

        var temp = Path.Combine(folder, $".mika-{Guid.NewGuid():N}.part");
        using var output = TransferJob.CreateTemporary(temp);
        var meter = new ArchiveMeter(progress);
        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            List<Packed> packed = [];
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (source, relative, directory) in Sources(selection, token))
                {
                    if (directory)
                    {
                        string member = relative + "/";
                        zip.CreateEntry(member);
                        packed.Add(new(member, 0, null));
                    }
                    else
                        packed.Add(PackFile(zip, source, relative, buffer, meter, token));
                    meter.Item();
                }
            }
            output.Flush();
            meter.Verify();
            VerifyArchive(output, packed, buffer, meter, token);
            meter.Report(true);
            token.ThrowIfCancellationRequested();
            TransferJob.CheckTemporary(output, temp);
            if (!FileRename.Try(output.SafeFileHandle, path, out int error))
            {
                var cause = new Win32Exception(error);
                throw new IOException(cause.Message, cause);
            }
            return path;
        }
        catch (Exception error)
        {
            try
            {
                TransferJob.CheckTemporary(output, temp);
                TransferJob.DiscardTemporary(output.SafeFileHandle);
            }
            catch (Exception cleanup)
            {
                throw new IOException(F("未能清理全部临时项目，请检查：{0}", temp), new AggregateException(error, cleanup));
            }
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    static IEnumerable<string> Children(string path)
    {
        // Keep ancestor handles open until their enumerators leave the stack.
        using var parent = TransferJob.OpenItem(path, 0, FileShare.ReadWrite);
        var flags = TransferJob.ReadBasic(parent).Attributes;
        if (TreeScan.Unsafe(flags) || !flags.HasFlag(FileAttributes.Directory)) throw UnsafeMember();
        foreach (var child in Directory.EnumerateFileSystemEntries(path)) yield return child;
    }

    static IEnumerable<(string Path, string Relative, bool Folder)> Sources(Entry[] selection, CancellationToken token)
    {
        var budget = new ZipBudget();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        Stack<(string Prefix, IEnumerator<string> Children)> stack = new();
        stack.Push(("", selection.Select(item => item.Path).GetEnumerator()));
        try
        {
            while (stack.TryPeek(out var frame))
            {
                token.ThrowIfCancellationRequested();
                if (!frame.Children.MoveNext())
                {
                    stack.Pop().Children.Dispose();
                    continue;
                }
                ZipBudget.CheckDepth(stack.Count);
                string path = frame.Children.Current;
                string name = Path.GetFileName(path);
                string relative = frame.Prefix + name;
                budget.Add(relative);
                if (!LocalFiles.ValidName(name) || !seen.Add(relative)) throw UnsafeMember();
                var flags = File.GetAttributes(path);
                if (TreeScan.Unsafe(flags)) throw new IOException(F("无法压缩链接或挂载点：{0}", path));
                bool folder = flags.HasFlag(FileAttributes.Directory);
                yield return (path, relative, folder);
                if (folder) stack.Push((relative + "/", Children(path).GetEnumerator()));
            }
        }
        finally { while (stack.TryPop(out var frame)) frame.Children.Dispose(); }
    }

    static Packed PackFile(ZipArchive zip, string path, string name, byte[] buffer,
        ArchiveMeter meter, CancellationToken token)
    {
        using var handle = TransferJob.OpenItem(path, 0x80000000, FileShare.Read);
        if (TransferJob.ReadBasic(handle).Attributes.HasFlag(FileAttributes.Encrypted))
            throw new IOException(F("无法将加密文件压缩为普通 ZIP：{0}", path));
        var revision = TransferJob.Revision(handle);
        using var file = new FileStream(handle, FileAccess.Read, 65536);
        var entry = zip.CreateEntry(name);
        var modified = DateTimeOffset.FromFileTime(revision.Modified);
        entry.LastWriteTime = modified.Year is >= 1980 and <= 2107 ? modified :
            new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var destination = entry.Open();
        var digest = CopyMember(file, destination, name, revision.Length, null, buffer, meter, token);
        if (TransferJob.Revision(handle) != revision) throw InvalidData(name);
        return new(name, revision.Length, digest);
    }

    static void VerifyArchive(Stream input, List<Packed> packed, byte[] buffer, ArchiveMeter meter,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count != packed.Count) throw UnsafeMember();
        for (int i = 0; i < packed.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = zip.Entries[i];
            var expected = packed[i];
            if (entry.FullName != expected.Name || entry.Length != expected.Length) throw InvalidData(expected.Name);
            if (expected.Digest == null)
            {
                if (entry.Crc32 != 0) throw InvalidData(expected.Name);
            }
            else
            {
                using var member = entry.Open();
                var actual = CopyMember(member, null, entry.FullName, entry.Length, entry.Crc32, buffer, meter, token);
                if (!actual.AsSpan().SequenceEqual(expected.Digest)) throw InvalidData(expected.Name);
            }
            meter.Item();
        }
    }
}
