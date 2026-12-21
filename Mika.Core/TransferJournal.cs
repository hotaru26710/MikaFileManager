using System.Text.Json;

namespace Mika.Core;

public sealed class TransferJournal(string path)
{
    // Preserve the original JSON shape and numeric Conflict values.
    record SavedJob(TransferSpec Spec, string State, string[] Errors, TransferSpec[]? FailedFiles,
        long Bytes = 0, long Total = 0, bool RetryBlocked = false);

    readonly object gate = new();
    long revision;
    bool readable;

    public TransferJob[] Load()
    {
        readable = false;
        SavedJob[] saved;
        try { saved = JsonSerializer.Deserialize<SavedJob[]>(File.ReadAllText(path)) ?? throw new JsonException(); }
        catch (FileNotFoundException) { saved = []; }
        catch (DirectoryNotFoundException) { saved = []; }
        var result = new List<TransferJob>();
        foreach (var row in saved)
        {
            if (row == null || !Valid(row.Spec) || row.Errors == null || row.FailedFiles?.Any(f => !Valid(f)) == true)
                throw new JsonException("传输记录无效");
            if (row.State is "完成" or "含跳过" or "已取消") continue;
            var job = new TransferJob(row.Spec)
            {
                Bytes = row.Bytes, Total = row.Total, RetryBlocked = row.RetryBlocked,
                State = row.State == "失败" ? "失败" : "待确认恢复"
            };
            job.Errors.AddRange(row.Errors);
            job.FailedFiles.AddRange(row.FailedFiles ?? []);
            result.Add(job);
        }
        readable = true;
        return result.ToArray();

        static bool Valid(TransferSpec? spec) => spec is { Source: not null, Destination: not null } && Path.IsPathFullyQualified(spec.Source) &&
            Path.IsPathFullyQualified(spec.Destination) && Enum.IsDefined(spec.Conflict);
    }

    public Task SaveAsync(IEnumerable<TransferJob> jobs)
    {
        if (!readable) return Task.FromException(new IOException("传输记录尚未成功读取"));
        // Capture on the dispatcher. Workers own their error lists until they return.
        var snapshot = jobs.Select(j => new SavedJob(j.Spec, j.State,
            j.State == "运行" ? [] : j.Errors.ToArray(), j.State == "运行" ? [] : j.FailedFiles.ToArray(),
            j.Bytes, j.Total, j.RetryBlocked)).ToArray();
        long version = Interlocked.Increment(ref revision);
        return Task.Run(() =>
        {
            lock (gate)
            {
                if (version != Interlocked.Read(ref revision)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + Guid.NewGuid().ToString("N");
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        JsonSerializer.Serialize(stream, snapshot);
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
            }
        });
    }
}
