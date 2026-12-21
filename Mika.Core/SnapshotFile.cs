using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static Mika.Core.UiText;

namespace Mika.Core;

public sealed record SnapshotInfo(string Key, string BlobId, long Modified);

// Keep each input stream open from verification through publication. The old
// format checks only the unnamed stream, never the contents of an ADS.
internal sealed class SnapshotFile : IDisposable
{
    const string Zone = ":Zone.Identifier:$DATA";
    readonly string path;
    readonly FileStream main;
    readonly List<FileStream> streams = [];
    readonly string[] names;
    readonly ReviewedFile content;
    readonly bool legacyZone;

    internal string Key { get; }
    internal string Hash => Convert.ToHexString(content.Digest);
    internal FileRevision Revision => content.Version;
    internal long Bytes => checked(Revision.Length + streams.Sum(stream => stream.Length));

    internal SnapshotFile(string path, CancellationToken token, bool blob = false, bool legacy = false, bool delete = false)
    {
        token.ThrowIfCancellationRequested();
        this.path = path;
        TreeScan.CheckDirectory(Path.GetDirectoryName(path)!);
        var handle = TransferJob.OpenItem(path, delete ? 0x80010000 : 0x80000000, FileShare.Read);
        try
        {
            var attributes = TransferJob.ReadBasic(handle).Attributes;
            if (TreeScan.Unsafe(attributes) || (attributes & (FileAttributes.Directory | FileAttributes.Encrypted)) != 0)
                throw new IOException(T("无法安全备份链接、占位符或加密文件。"));
            if (blob && FolderUsage.Inspect(handle).Links != 1) throw new IOException(T("版本内容损坏"));
            var revision = TransferJob.Revision(handle);
            main = new FileStream(handle, FileAccess.Read, 1);
            if (legacy)
            {
                names = TransferJob.NamedStreams(path);
                content = new(revision, TransferJob.Digest(main, token), []);
                legacyZone = names.Contains(Zone, StringComparer.OrdinalIgnoreCase);
                Key = Hash;
            }
            else
            {
                content = TransferJob.Snapshot(path, main, revision, token, held: streams);
                names = content.Streams.Select(item => item.Name).ToArray();
                Key = ContentKey(content);
            }
        }
        catch
        {
            foreach (var stream in streams) stream.Dispose();
            handle.Dispose();
            throw;
        }
    }

    static string ContentKey(ReviewedFile data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("Mika snapshot v2\0"u8);
        hash.AppendData(data.Digest);
        Span<byte> length = stackalloc byte[4];
        // NamedStreams uses ordinal order. Frame each UTF-16 stream name and
        // append the fixed-size digest of its bytes, including empty streams.
        foreach (var (name, digest) in data.Streams)
        {
            BinaryPrimitives.WriteInt32LittleEndian(length, name.Length);
            hash.AppendData(length);
            hash.AppendData(MemoryMarshal.AsBytes(name.AsSpan()));
            hash.AppendData(digest);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal void CheckUnchanged()
    {
        if (TransferJob.Revision(main.SafeFileHandle) != Revision || !names.SequenceEqual(TransferJob.NamedStreams(path)))
            throw new IOException(T("备份损坏或源文件发生变化"));
    }

    internal void Remove()
    {
        CheckUnchanged();
        if (FolderUsage.Inspect(main.SafeFileHandle).Links != 1) throw new IOException(T("版本内容损坏"));
        TransferJob.MarkForDeletion(main.SafeFileHandle);
    }

    static void WriteVerified(Stream input, FileStream output, byte[] expected, byte[] buffer, CancellationToken token)
    {
        input.Position = 0;
        while (true)
        {
            PlatformJob.Checkpoint(token);
            int read = input.Read(buffer);
            if (read == 0) break;
            output.Write(buffer, 0, read);
        }
        output.Flush(true);
        output.Position = 0;
        if (!TransferJob.Digest(output, token).AsSpan().SequenceEqual(expected))
            throw new IOException(T("文件副本校验失败。"));
    }

    internal string Publish(string destination, long modified, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, $".mika-{Guid.NewGuid():N}.part");
        using var output = TransferJob.CreateTemporary(temp);
        List<FileStream> held = [];
        List<string> created = [];
        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        void CheckOutput()
        {
            if (FolderUsage.Inspect(output.SafeFileHandle).Links != 1 ||
                !created.SequenceEqual(TransferJob.NamedStreams(temp))) throw new IOException(T("文件副本校验失败。"));
        }
        void AddStream(string name, Stream input, byte[] expected)
        {
            var target = File.Open(temp + name, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
            created.Add(name);
            held.Add(target);
            WriteVerified(input, target, expected, buffer, token);
        }
        try
        {
            WriteVerified(main, output, content.Digest, buffer, token);
            for (int i = 0; i < streams.Count; i++)
                AddStream(names[i], streams[i], content.Streams[i].Digest);
            if (legacyZone)
            {
                // Never disclose an unverified source URL or lower an existing
                // restriction when restoring a shared legacy blob.
                var marker = "[ZoneTransfer]\r\nZoneId=4\r\n"u8.ToArray();
                using var zone = new MemoryStream(marker);
                AddStream(Zone, zone, SHA256.HashData(marker));
            }
            CheckUnchanged();
            CheckOutput();
            File.SetLastWriteTimeUtc(output.SafeFileHandle, DateTime.FromFileTimeUtc(modified));
            string id = FolderUsage.Inspect(output.SafeFileHandle).Id;
            token.ThrowIfCancellationRequested();
            if (!FileRename.Try(output.SafeFileHandle, destination, out int error))
            {
                var cause = new Win32Exception(error);
                throw new IOException(cause.Message, cause);
            }
            return id;
        }
        catch (Exception error)
        {
            try
            {
                CheckOutput();
                TransferJob.DiscardTemporary(output.SafeFileHandle);
            }
            catch (Exception cleanup)
            {
                throw new IOException(F("未能清理全部临时项目，请检查：{0}", temp), new AggregateException(error, cleanup));
            }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            foreach (var stream in held) stream.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var stream in streams) stream.Dispose();
        main.Dispose();
    }
}
