using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using static Mika.Core.UiText;

namespace Mika.Core;

public sealed partial class TransferJob
{
    internal sealed class FolderPlan(string source, FolderPlan? parent)
    {
        public readonly string Source = source;
        public readonly FolderPlan? Parent = parent;
        public readonly List<string> Files = [];
        public List<string>? MoveIds;
        public string? SourceId, TargetId;
        public string Target = "";
        public DateTime Modified;
        public FileAttributes Attributes;
    }

    readonly record struct Child(string Name, FileAttributes Attributes, long Length);

    void Checkpoint(CancellationToken token)
    {
        PlatformJob.Checkpoint(token);
        Running.Wait(token);
    }

    // Keep names, not a full path and a live FileInfo for every file. Complete all
    // directory and link checks before creating even the root destination.
    internal List<FolderPlan> ScanTree(string root, CancellationToken token)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 65536 };
        List<FolderPlan> plan = [];
        Stack<FolderPlan> pending = new();
        pending.Push(new(root, null));
        Count = 0;
        Total = 0;
        while (pending.TryPop(out var folder))
        {
            Checkpoint(token);
            Current = folder.Source;
            if (!Spec.Move) TreeScan.CheckDirectory(folder.Source);
            using var handle = Spec.Move ? PinDirectory(folder.Source) : OpenItem(folder.Source, 0, FileShare.ReadWrite);
            if (Spec.Move) RequireNoDirectoryStreams(folder.Source);
            folder.SourceId = FolderUsage.TryIdentity(handle);
            if (folder.SourceId == null && !AllowUnidentifiedCopy)
                throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
            if (folder.Parent == null && Spec.SourceId != null && Spec.SourceId != folder.SourceId)
            {
                RetryBlocked = true;
                throw new IOException(F("原项目已被替换或链接：{0}", folder.Source));
            }
            var info = DirectoryDetails(handle, folder.Source);
            folder.Modified = DateTime.FromFileTimeUtc(info.Modified);
            folder.Attributes = info.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly);
            plan.Add(folder);
            var children = new FileSystemEnumerable<Child>(folder.Source,
                static (ref FileSystemEntry item) => new(item.FileName.ToString(), item.Attributes, item.Length), options);
            foreach (var child in children)
            {
                Checkpoint(token);
                if (TreeScan.Unsafe(child.Attributes))
                    throw new IOException(F("原项目已被替换或链接：{0}", Path.Combine(folder.Source, child.Name)));
                if ((child.Attributes & FileAttributes.Directory) != 0)
                    pending.Push(new(Path.Combine(folder.Source, child.Name), folder));
                else
                {
                    folder.Files.Add(child.Name);
                    if (Spec.Move)
                    {
                        // Directories move here only across volumes. A later replacement
                        // must never become the file removed from the source tree.
                        var id = Identity(Path.Combine(folder.Source, child.Name)) ??
                            throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
                        (folder.MoveIds ??= []).Add(id);
                    }
                    checked { Count++; Total += child.Length; }
                }
            }
        }
        return plan;
    }

    static BasicInformation DirectoryDetails(SafeFileHandle handle, string path)
    {
        var info = ReadBasic(handle);
        if (TreeScan.Unsafe(info.Attributes) || (info.Attributes & FileAttributes.Directory) == 0)
            throw new IOException(F("原项目已被替换或链接：{0}", path));
        return info;
    }

    SafeFileHandle HoldFolder(string path, string? expected)
    {
        TreeScan.CheckDirectory(path);
        var handle = OpenItem(path, 0, FileShare.ReadWrite);
        try
        {
            DirectoryDetails(handle, path);
            if (expected != null && FolderUsage.TryIdentity(handle) != expected)
            {
                RetryBlocked = true;
                throw new IOException(T("所在文件夹已被替换。"));
            }
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    void CopyTree(string root, string destination, CancellationToken token, PlatformStore.TransferHistory? sharedHistory)
    {
        var folders = ScanTree(root, token);
        Checkpoint(token);
        bool merge = Spec.Conflict is Conflict.Replace or Conflict.Newer;
        using var localHistory = sharedHistory == null && Store != null && Count > 1 ? new PlatformStore.TransferHistory(Store) : null;
        var history = sharedHistory ?? localHistory;
        foreach (var folder in folders)
        {
            Checkpoint(token);
            Current = folder.Source;
            using var source = HoldFolder(folder.Source, folder.SourceId);
            var parent = folder.Parent;
            using var parentHandle = parent == null ? null : HoldFolder(parent.Target, parent.TargetId);
            var target = parent == null ? destination :
                Path.Combine(parent.Target, Path.GetFileName(folder.Source));
            if (merge) Directory.CreateDirectory(target);
            else if (parent == null)
            {
                var reserved = CreateUniqueDirectory(target, token);
                if (reserved == null) { Skipped++; return; }
                target = reserved;
            }
            else if (!CreateDirectoryW(target, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            folder.Target = target;
            if (parent == null) ResultPath = target;
            using var output = HoldFolder(target, null);
            folder.TargetId = FolderUsage.TryIdentity(output);
            if (folder.TargetId == null && !AllowUnidentifiedCopy)
                throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
            for (int i = 0; i < folder.Files.Count; i++)
            {
                Checkpoint(token);
                var name = folder.Files[i];
                Current = Path.Combine(folder.Source, name);
                CopyFile(new FileInfo(Current), Path.Combine(target, name), token, history, child: true, folder.MoveIds?[i]);
            }
        }

        if (merge || Errors.Count != 0 || Skipped != 0) return;
        // Parents are visited first and finalized last. Never recursively remove
        // children that arrived after scanning, or modify a replaced folder.
        for (int i = folders.Count - 1; i >= 0; i--)
        {
            Checkpoint(token);
            var folder = folders[i];
            using var output = HoldFolder(folder.Target, folder.TargetId);
            Directory.SetLastWriteTimeUtc(folder.Target, folder.Modified);
            if (folder.Attributes != 0)
                File.SetAttributes(folder.Target, File.GetAttributes(folder.Target) | folder.Attributes);
            if (Spec.Move) RemoveEmptySource(folder.Source, folder.SourceId!);
        }
    }
}
