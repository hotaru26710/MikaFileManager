using static Mika.Core.UiText;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mika.Core;

public enum FileAction { Copy, Move, Rename, Delete, PermanentDelete }
public sealed class DeletionHistoryException(Exception error) :
    IOException(F("已删除，无法保存操作记录。{0}", error.Message), error);

[SupportedOSPlatform("windows")]
public static partial class ShellFiles
{
    // FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOCONFIRMMKDIR | FOF_NOERRORUI |
    // FOF_NO_CONNECTED_ELEMENTS | FOFX_EARLYFAILURE. Never act on unselected companion folders.
    const uint noDialogs = 0x4 | 0x10 | 0x200 | 0x400 | 0x2000 | 0x100000;

    public static Task ExecuteAsync(FileAction action, string[] paths, string target, nint owner,
        IProgress<int>? progress = null) => ExecuteCore(action, paths, target, owner, progress, null);

    public static Task DeleteAsync(DeletionPlan plan, nint owner, IProgress<int>? progress = null,
        CancellationToken preparation = default, IProgress<(int Completed, int Total)>? backup = null,
        Action? committing = null)
    {
        if (plan.Recycled != null) throw new InvalidOperationException(T("回收站内容已变化，请刷新"));
        return ExecuteCore(plan.Permanent ? FileAction.PermanentDelete : FileAction.Delete, plan.Paths, "", owner,
            progress, null, plan, preparation, backup, committing);
    }

    internal static Task RecycleCopiesAsync(string[] targets, PathEdit.CopyGuard verified, nint owner, IProgress<int>? progress) =>
        ExecuteCore(FileAction.Delete, targets, "", owner, progress, verified);

    public static Task<RenameResult> RenameAsync(BatchRename selection, string name) =>
        Task.Run(() => RenameOne(selection.Single(name), PlatformStore.Current));

    internal static RenameResult RenameOne(RenameStep step, PlatformStore? store)
    {
        string? hash = null, identity = null;
        string status = "批次返回";
        if (store != null && !step.Source.Folder && step.Changed)
        {
            try
            {
                using var handle = TransferJob.OpenItem(step.Source.Path, 0x80000000, FileShare.Read);
                var info = FolderUsage.Inspect(handle, out var id);
                if (id == step.FileId && info.Links == 1 && info.Bytes <= 64L << 20 &&
                    !TreeScan.Unsafe(TransferJob.ReadBasic(handle).Attributes))
                {
                    using var input = new FileStream(handle, FileAccess.Read, 1);
                    hash = Versions.Hash(input);
                    identity = info.Id;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Extended history is optional. ApplyTracked still checks the actual item by handle.
                status = "仅记录，无法校验：" + e.Message;
            }
        }
        var result = BatchRename.ApplyTracked([step]);
        if (store == null || !step.Changed) return result;
        try
        {
            store.Log("Rename", step.Source.Path, step.Target, "Shell", result.Error?.Message ?? status,
                result.Error == null ? hash : null, PlatformStore.NewId(), result.Error == null ? identity : null);
        }
        catch (Exception error)
        {
            // A logging failure must not hide the completed rename from Ctrl+Z.
            if (result.Error == null) return result with
            {
                Error = new IOException(F("已重命名，无法保存操作记录。{0}", error.Message), error)
            };
            System.Diagnostics.Trace.TraceWarning(error.Message);
        }
        return result;
    }

    static Task ExecuteCore(FileAction action, string[] paths, string target, nint owner,
        IProgress<int>? progress, PathEdit.CopyGuard? verified, DeletionPlan? plan = null,
        CancellationToken preparation = default, IProgress<(int Completed, int Total)>? backup = null,
        Action? committing = null)
    {
        if (action == FileAction.Rename)
            return Task.Run(() =>
            {
                Validate(action, paths, target);
                var batch = BatchRename.Capture([new Entry(paths[0], Directory.Exists(paths[0]), "")]);
                var result = RenameOne(batch.Single(target), PlatformStore.Current);
                if (result.Error != null) throw result.Error;
            });

        if (action is FileAction.Copy or FileAction.Move)
            return Task.Run(() =>
            {
                Validate(action, paths, target);
                foreach (var path in paths)
                {
                    var job = new TransferJob(new(path, target, action == FileAction.Move, Conflict.KeepBoth, true, 0));
                    job.Run();
                    if (job.Errors.Count != 0) throw new IOException(string.Join(Environment.NewLine, job.Errors));
                }
            });

        if (plan == null && verified == null) paths = (string[])paths.Clone();
        return DeleteBatch();

        async Task DeleteBatch()
        {
            var store = PlatformStore.Current;
            var versions = store == null ? null : new Versions(store);
            var batch = PlatformStore.NewId();
            Dictionary<string, Operation>? protectedFiles = null;
            void Check(string path)
            {
                if (verified != null) verified.BeforeDelete(path);
                else plan!.BeforeDelete(path);
                if (protectedFiles != null && protectedFiles.TryGetValue(path, out var op))
                    versions!.CheckBeforeDelete(op);
            }

            try
            {
                await Task.Run(() =>
                {
                    Validate(action, paths, target);
                    if (verified == null)
                        plan ??= new DeletionPlan(paths, action == FileAction.PermanentDelete, token: preparation);
                    plan?.VerifyAll(preparation);
                    if (versions == null) return;
                    var saved = versions.ProtectBatch(paths, batch, preparation,
                        (completed, total) => backup?.Report((completed, total)));
                    if (saved.Length > 0)
                        protectedFiles = saved.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
                }, preparation);
                // Resume on the initiating context to retire Stop before committing.
                preparation.ThrowIfCancellationRequested();
                committing?.Invoke();
                preparation.ThrowIfCancellationRequested();
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    try
                    {
                        Delete(paths, owner, action == FileAction.Delete, progress, Check,
                            verified?.Receipts ?? plan!.Receipts);
                        done.SetResult();
                    }
                    catch (Exception error) { done.SetException(error); }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                await done.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (preparation.IsCancellationRequested &&
                error.CancellationToken == preparation) { throw; }
            catch (Exception error)
            {
                try { await Task.Run(() => store?.LogDeletion(action, paths, target, batch, error.Message)).ConfigureAwait(false); }
                catch (Exception logError) { System.Diagnostics.Trace.TraceWarning(logError.Message); }
                throw;
            }
            try { store?.LogDeletion(action, paths, target, batch, "批次返回"); }
            catch (Exception error) { throw new DeletionHistoryException(error); }
        }
    }

    internal static void Validate(FileAction action, string[] paths, string target)
    {
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        if (paths.Length == 0 || paths.Any(p => !Path.IsPathFullyQualified(p) ||
            Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))) == null ||
            Path.GetFileName(Path.TrimEndingDirectorySeparator(p)) is "." or ".."))
            throw new IOException(T("请选择有效的文件或文件夹，不能操作磁盘根目录。"));
        if (action == FileAction.Rename)
        {
            if (paths.Length != 1 || !LocalFiles.ValidName(target))
                throw new IOException(T("请输入有效的名称，不可包含路径或以空格、句点结尾。"));
        }
        if (action is FileAction.Copy or FileAction.Move)
        {
            if (!Directory.Exists(target)) throw new DirectoryNotFoundException(T("目标文件夹不可用。"));
            foreach (var path in paths)
            {
                var relative = Path.GetRelativePath(path, target);
                if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
                    !relative.StartsWith(@"..\", StringComparison.Ordinal)))
                    throw new IOException(T("不能将文件夹放入自身或其子目录。"));
            }
        }
    }

    static void CheckDeletion(nint raw, Action<string> check)
    {
        var item = (IShellItem)Marshal.GetObjectForIUnknown(raw);
        try
        {
            item.GetDisplayName(fileSystemPath, out var path);
            check(path);
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    static void Delete(string[] paths, nint owner, bool recycle, IProgress<int>? progress, Action<string> check,
        RecycleReceipts receipts)
    {
        var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!;
        var op = (IFileOperation)Activator.CreateInstance(type)!;
        var items = new List<object>();
        IShellItem Item(string path)
        {
            var iid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
            SHCreateItemFromParsingName(path, 0, ref iid, out var item);
            items.Add(item);
            return item;
        }
        var guard = new DeleteGuard(recycle, progress, raw => CheckDeletion(raw, check),
            recycle && paths.Length is > 1 and <= 4096 ? raw => CheckDeletion(raw, receipts.Record) : null);
        IOException Rejected(Exception reason) =>
            new(F("已处理 {0} / {1} 项。{2}", guard.Completed, paths.Length, reason.Message), reason);
        try
        {
            const uint recycleOnDelete = 0x80000;
            op.SetOwnerWindow(owner);
            op.SetOperationFlags(noDialogs | (recycle ? recycleOnDelete : 0));
            foreach (var path in paths) op.DeleteItem(Item(path), guard);
            op.PerformOperations();
            op.GetAnyOperationsAborted(out bool aborted);
            if (guard.Rejection != null) throw Rejected(guard.Rejection);
            if (guard.Refused) throw new IOException(T("无法移入回收站，已停止删除。"));
            Marshal.ThrowExceptionForHR(guard.Failure);
            if (aborted || guard.Completed < paths.Length || paths.Any(Path.Exists))
                throw new IOException(F("已删除 {0} / {1} 项，请检查剩余项目。", guard.Completed, paths.Length));
        }
        catch (COMException) when (guard.Rejection != null)
        {
            throw Rejected(guard.Rejection);
        }
        catch (COMException ex) when (guard.Refused)
        {
            throw new IOException(T("无法移入回收站，已停止删除。"), ex);
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80270000)) // COPYENGINE_E_USER_CANCELLED
        {
            throw new OperationCanceledException(T("操作已取消，请核对已完成的项目。"), ex);
        }
        finally
        {
            receipts.Completed = guard.Completed;
            Marshal.ReleaseComObject(op);
            foreach (var item in items) Marshal.ReleaseComObject(item);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, nint context, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out IEnumShellItems items);
        void GetParent();
        void GetDisplayName(uint type, [MarshalAs(UnmanagedType.LPWStr)] out string path);
        void GetAttributes(uint mask, out uint attributes);
    }

    // Keep unused slots in the native IFileOperation vtable in declaration order.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow(nint window);
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        void MoveItem([MarshalAs(UnmanagedType.Interface)] IShellItem item, [MarshalAs(UnmanagedType.Interface)] IShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? name, nint sink);
        void MoveItems();
        void CopyItem();
        void CopyItems();
        void DeleteItem([MarshalAs(UnmanagedType.Interface)] IShellItem item,
            [MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink? sink);
        void DeleteItems();
        void NewItem();
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
