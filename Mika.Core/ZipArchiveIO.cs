using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using static Mika.Core.UiText;

namespace Mika.Core;

public readonly record struct ArchiveProgress(bool Verifying, int Items, long Bytes);

public static partial class ExplorerFiles
{
    internal sealed class ArchiveMeter(IProgress<ArchiveProgress>? progress)
    {
        ArchiveProgress state;
        long next;

        internal void Verify()
        {
            state = new(true, 0, 0);
            Report(true);
        }

        internal void Bytes(int read)
        {
            state = state with { Bytes = state.Bytes + read };
            Report(state.Bytes == read);
        }

        internal void Item()
        {
            state = state with { Items = state.Items + 1 };
            Report(false);
        }

        internal void Report(bool force)
        {
            if (progress == null || !force && Environment.TickCount64 < next) return;
            next = Environment.TickCount64 + 125;
            progress.Report(state);
        }
    }

    // Budget includes implicit directories. Apply the same limits to archives
    // that we create so they can also be extracted by Mika.
    sealed class ZipBudget
    {
        long remaining = 32L * 1024 * 1024;

        internal static void CheckDepth(int depth)
        {
            if (depth > 512) throw TooLarge();
        }

        internal void Add(string path)
        {
            remaining -= path.Length + 64;
            if (remaining < 0) throw TooLarge();
        }

        static IOException TooLarge() => new(T("压缩包的目录层级或文件列表过大。"));
    }

    static IOException InvalidData(string member) => new(F("压缩包中的文件校验失败：{0}", member));

    static byte[] CopyMember(Stream source, Stream? target, string name, long length, uint? expectedCrc,
        byte[] buffer, ArchiveMeter? meter, CancellationToken token)
    {
        var crc = expectedCrc.HasValue ? new Crc32() : null;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long left = length;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = source.Read(buffer);
            if (read == 0) break;
            if (read > left) throw InvalidData(name);
            left -= read;
            crc?.Append(buffer.AsSpan(0, read));
            digest.AppendData(buffer, 0, read);
            target?.Write(buffer, 0, read);
            meter?.Bytes(read);
        }
        if (left != 0 || crc?.GetCurrentHashAsUInt32() != expectedCrc) throw InvalidData(name);
        return digest.GetHashAndReset();
    }
}
