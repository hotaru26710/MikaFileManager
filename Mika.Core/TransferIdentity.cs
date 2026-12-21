using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static Mika.Core.UiText;

namespace Mika.Core;

public sealed partial class TransferJob
{
    Exception? preparationError;
    public bool RetryBlocked { get; internal set; }
    public bool CanRetry => !RetryBlocked && Identified(Spec) && FailedFiles.All(Identified);

    static bool Identified(TransferSpec item) =>
        !string.IsNullOrEmpty(item.SourceId) && !string.IsNullOrEmpty(item.DestinationId);

    internal static SafeFileHandle OpenItem(string path, uint access = 0,
        FileShare share = FileShare.ReadWrite | FileShare.Delete)
    {
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, access, share, 0, FileMode.Open, backupSemantics | openReparsePoint, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    public static string? Identity(string path)
    {
        using var handle = OpenItem(path);
        return FolderUsage.TryIdentity(handle);
    }

    // Run off the dispatcher before publishing the batch. One unavailable item does
    // not prevent the other selected items from entering the queue.
    public static void PrepareBatch(IEnumerable<TransferJob> jobs)
    {
        var targets = new Dictionary<string, string?>(StringComparer.Ordinal);
        var suffixes = new Dictionary<(string Path, bool Directory), int>();
        foreach (var job in jobs)
        {
            job.suffixes = suffixes;
            var item = job.Spec;
            if (Identified(item)) continue;
            try
            {
                if (!targets.TryGetValue(item.Destination, out var targetId))
                    targets[item.Destination] = targetId = Identity(item.Destination);
                job.Spec = item with { SourceId = item.SourceId ?? Identity(item.Source),
                    DestinationId = item.DestinationId ?? targetId };
                if (!Identified(job.Spec) && !job.AllowUnidentifiedCopy)
                    throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
            {
                job.preparationError = ex;
            }
        }
    }

    bool AllowUnidentifiedCopy => !Spec.Move && Spec.Resume == null &&
        Spec.Conflict is Conflict.KeepBoth or Conflict.Skip;

    void VerifyEndpoints(string source, SafeFileHandle destination)
    {
        var targetId = FolderUsage.TryIdentity(destination);
        if (targetId == null && !AllowUnidentifiedCopy)
            throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
        if (Spec.DestinationId != null && Spec.DestinationId != targetId)
        {
            RetryBlocked = true;
            throw new IOException(T("所在文件夹已被替换。"));
        }
        using var handle = OpenItem(source);
        VerifySource(handle);
        Spec = Spec with { DestinationId = targetId };
    }

    void VerifySource(SafeFileHandle handle)
    {
        var id = FolderUsage.TryIdentity(handle);
        if (id == null && !AllowUnidentifiedCopy)
            throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
        if (Spec.SourceId == null) Spec = Spec with { SourceId = id };
        else if (Spec.SourceId != id)
        {
            RetryBlocked = true;
            throw new IOException(F("原项目已被替换或链接：{0}", Spec.Source));
        }
    }

    void RecordFailedFile(string source, string destination, bool child, string? plannedId)
    {
        var item = Spec with { Source = source, Destination = destination, Conflict = Conflict.KeepBoth };
        if (child)
        {
            try { item = item with { SourceId = plannedId ?? Identity(source), DestinationId = Identity(destination) }; }
            catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
            {
                RetryBlocked = true;
                Errors.Add(source + " · " + ex.Message);
                return;
            }
        }
        FailedFiles.Add(item);
    }

    public void Fail(Exception error)
    {
        // A fatal directory error may leave unvisited subtrees not listed in FailedFiles.
        if (FailedFiles.Count > 0 || ResultPath != null) RetryBlocked = true;
        Errors.Add(error.Message);
        State = "失败";
    }

    public TransferJob[] RetryJobs()
    {
        if (State is not ("失败" or "待确认恢复") || !CanRetry) return [];
        IEnumerable<TransferSpec> retry = FailedFiles.Count > 0 ? FailedFiles : [Spec];
        return retry.Select(file => new TransferJob(file with
        {
            Conflict = file.Conflict == Conflict.Ask ? Conflict.Ask : Conflict.KeepBoth,
            Review = null,
            Resume = State == "失败" ? null : file.Resume
        })).ToArray();
    }
}
