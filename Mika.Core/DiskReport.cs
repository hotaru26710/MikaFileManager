using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Mika.Core;

public record DiskItem(string Path, string Id, long Bytes, long Allocation, uint Links, DateTime Modified);
public record SpaceSample(string Root, DateTimeOffset Time, long Bytes, long Allocated, long Free,
    long Capacity = 0, Dictionary<string,long>? Folders = null, string[]? Large = null)
{
    public double? DaysLeft(SpaceSample previous)
    {
        double days = (Time-previous.Time).TotalDays;
        if (days < 1 || previous.Root != Root || previous.Free <= Free || previous.Capacity != Capacity) return null;
        return Free * days / (previous.Free-Free);
    }
}
public record DiskReport(DiskItem[] Files, int Skipped)
{
    public static DiskReport Scan(PlatformStore store, string root, CancellationToken token)
    {
        Directory.CreateDirectory(store.Root);
        using var catalog = new Catalog(Path.Combine(store.Root, "analysis.db"), root, [store.Root]);
        catalog.Update(token);
        Dictionary<string,DiskItem> files = [];
        int skipped = 0;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount), CancellationToken = token
        };
        foreach (var batch in catalog.Find((e, _) => !e.Folder, token).Chunk(256))
        {
            var found = new DiskItem?[batch.Length];
            int failed = 0;
            try
            {
                Parallel.For(0, batch.Length, options, i =>
                {
                    var item = batch[i];
                    try
                    {
                        var f = FolderUsage.Inspect(item.Path);
                        found[i] = new(item.Path, f.Id, f.Bytes, f.Allocation, f.Links, item.Modified!.Value);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Interlocked.Increment(ref failed);
                    }
                });
            }
            catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
            skipped += failed;
            foreach (var f in found)
                if (f != null) files.TryAdd(f.Id, f);
        }
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        store.Put("space", PlatformStore.NewId(), new SpaceSample(root, DateTimeOffset.UtcNow,
            files.Values.Sum(f => f.Bytes), files.Values.Sum(f => f.Allocation), drive.AvailableFreeSpace,
            drive.TotalSize,files.Values.GroupBy(f => Path.GetDirectoryName(f.Path)!)
                .Select(g => (g.Key,Size:g.Sum(f => f.Bytes))).OrderByDescending(x => x.Size).Take(100)
                .ToDictionary(x => x.Key,x => x.Size),
            files.Values.Where(f => f.Bytes >= 104857600).OrderByDescending(f => f.Bytes).Take(100).Select(f => f.Path).ToArray()));
        return new([.. files.Values], skipped + catalog.Skipped);
    }

    const int HashBufferSize = 65536;

    static List<DiskItem[]> DuplicateGroups(IGrouping<long, DiskItem> size, CancellationToken token)
    {
        var files = size.ToArray();
        var buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            string DigestFile(DiskItem file, bool partial)
            {
                PlatformJob.Checkpoint(token);
                using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                do
                {
                    PlatformJob.Checkpoint(token);
                    int count = input.ReadAtLeast(buffer, HashBufferSize, false);
                    if (count == 0) break;
                    hash.AppendData(buffer, 0, count);
                    if (count < HashBufferSize) break;
                } while (!partial);
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            var prefix = new (DiskItem Item, string Hash)[files.Length];
            for (int i = 0; i < files.Length; i++) prefix[i] = (files[i], DigestFile(files[i], true));
            List<DiskItem[]> groups = [];
            foreach (var samePrefix in prefix.GroupBy(x => x.Hash, StringComparer.Ordinal).Where(g => g.Count() > 1))
            {
                // Files no larger than the prefix buffer were already hashed in full.
                if (size.Key <= HashBufferSize)
                {
                    groups.Add(Order(samePrefix.Select(x => x.Item)));
                    continue;
                }
                var full = new (DiskItem Item, string Hash)[samePrefix.Count()];
                int index = 0;
                foreach (var entry in samePrefix) full[index++] = (entry.Item, DigestFile(entry.Item, false));
                foreach (var sameContent in full.GroupBy(x => x.Hash, StringComparer.Ordinal).Where(g => g.Count() > 1))
                    groups.Add(Order(sameContent.Select(x => x.Item)));
            }
            return groups;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        static DiskItem[] Order(IEnumerable<DiskItem> group) => group.OrderByDescending(f => f.Modified).ToArray();
    }

    public IEnumerable<DiskItem[]> Duplicates(CancellationToken token)
    {
        const int batchSize = 32;
        var sizes = Files.GroupBy(f => f.Bytes).Where(g => g.Count() > 1).ToArray();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount), CancellationToken = token
        };
        for (int start = 0; start < sizes.Length; start += batchSize)
        {
            int count = Math.Min(batchSize, sizes.Length - start);
            var results = new List<DiskItem[]>?[count];
            try
            {
                Parallel.For(0, count, options, i => results[i] = DuplicateGroups(sizes[start + i], token));
            }
            catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
            foreach (var group in results)
            {
                if (group == null) continue;
                foreach (var items in group) yield return items;
            }
        }
    }

    public static DiskItem Keep(DiskItem[] group,string strategy,string preferred) => strategy switch
    {
        "保留最新" => group.MaxBy(f => f.Modified)!,
        "保留最旧" => group.MinBy(f => f.Modified)!,
        "优先目录" when Path.IsPathFullyQualified(preferred) =>
            group.FirstOrDefault(f => Versions.Inside(preferred,f.Path)) ?? group.MaxBy(f => f.Modified)!,
        "指定文件" => group.FirstOrDefault(f => f.Path.Equals(preferred,StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("指定文件不在本组"),
        _ => throw new IOException("请输入要保留的目录或文件路径")
    };

    public static DiskItem[] VerifyPlan(DiskItem[] group, DiskItem keep, CancellationToken token)
    {
        if (group.Length < 2 || !group.Contains(keep) || group.Select(f => f.Id).Distinct().Count() != group.Length)
            throw new IOException("重复组不完整");
        static FileStream Open(DiskItem item)
        {
            PreviewReader.Validate(item.Path);
            using var guard = File.OpenRead(item.Path);
            var current = FolderUsage.Inspect(guard.SafeFileHandle);
            if (current.Id != item.Id || current.Bytes != item.Bytes || current.Links != item.Links)
                throw new IOException("文件已替换或链接数发生变化");
            TransferJob.RequirePlainStream(item.Path);
            return File.OpenRead(item.Path);
        }
        using var source = Open(keep);
        var a = new byte[131072];
        var b = new byte[a.Length];
        var candidates = group.Where(f => f.Id != keep.Id && f.Links == 1).ToArray();
        foreach (var item in candidates)
        {
            using var file = Open(item);
            source.Position = 0;
            if (file.Length != source.Length) throw new IOException("长度不同");
            while (source.Position < source.Length)
            {
                PlatformJob.Checkpoint(token);
                int n = source.ReadAtLeast(a,a.Length,false);
                file.ReadExactly(b.AsSpan(0,n));
                if (!a.AsSpan(0,n).SequenceEqual(b.AsSpan(0,n))) throw new IOException("内容已变化，请重新查重");
            }
        }
        return candidates;
    }
}
