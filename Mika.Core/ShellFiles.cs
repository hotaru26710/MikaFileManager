using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mika.Core;

public enum FileAction { Copy, Move, Rename, Delete }

[SupportedOSPlatform("windows")]
public static class ShellFiles
{
    public static Task ExecuteAsync(FileAction action, string[] paths, string target, nint owner)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var store = PlatformStore.Current;
                var batch = PlatformStore.NewId();
                Validate(action, paths, target);
                var destination = action == FileAction.Rename
                    ? Path.Combine(Path.GetDirectoryName(paths[0])!, target) : target;
                string? hash = null, identity = null;
                string result = "批次返回";
                try
                {
                    if (store != null && action == FileAction.Rename && File.Exists(paths[0]))
                    {
                        try
                        {
                            if (new FileInfo(paths[0]).Length <= 64L << 20)
                            {
                                identity = FolderUsage.Inspect(paths[0]).Id;
                                hash = Versions.Hash(paths[0]);
                            }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        { result = "仅记录，无法校验：" + e.Message; }
                    }
                    if (store != null && action == FileAction.Delete)
                        foreach (var path in paths) new Versions(store).Protect(path,batch);
                    if (store != null && action != FileAction.Delete)
                        foreach (var path in paths)
                        {
                            var to = action == FileAction.Rename ? destination : Path.Combine(target,Path.GetFileName(path));
                            if (Path.Exists(to) && !path.Equals(to,StringComparison.OrdinalIgnoreCase))
                                new Versions(store).Protect(to);
                        }
                    Execute(action, paths, target, owner);
                }
                catch (Exception error)
                {
                    foreach (var path in paths) store?.Log(action.ToString(), path, destination, "Shell", error.Message, null, batch);
                    throw;
                }
                foreach (var path in paths) store?.Log(action.ToString(), path, destination, "Shell", result, hash, batch, identity);
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    internal static void Validate(FileAction action, string[] paths, string target)
    {
        if (paths.Length == 0 || paths.Any(p => !Path.IsPathFullyQualified(p) ||
            Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)) == null))
            throw new IOException("请选择有效的文件或文件夹，不能操作磁盘根目录。");
        if (action == FileAction.Rename)
        {
            if (paths.Length != 1 || string.IsNullOrWhiteSpace(target) ||
                target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || target.EndsWith('.') || target.EndsWith(' '))
                throw new IOException("请输入有效的名称，不可包含路径或以空格、句点结尾。");
        }
        if (action is FileAction.Copy or FileAction.Move)
        {
            if (!Directory.Exists(target)) throw new DirectoryNotFoundException("目标文件夹不可用。");
            foreach (var path in paths)
            {
                var relative = Path.GetRelativePath(path, target);
                if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
                    !relative.StartsWith(@"..\", StringComparison.Ordinal)))
                    throw new IOException("不能将文件夹放入自身或其子目录。");
            }
        }
    }

    static void Execute(FileAction action, string[] paths, string target, nint owner)
    {
        Validate(action, paths, target);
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
        try
        {
            const uint allowUndo = 0x40, recycle = 0x80000, warnIfPermanent = 0x4000, renameOnCollision = 8, silent = 4;
            op.SetOwnerWindow(owner);
            bool duplicate = action == FileAction.Copy && paths.All(p =>
                Path.GetRelativePath(Path.GetDirectoryName(p)!, target) == ".");
            op.SetOperationFlags(allowUndo | (action == FileAction.Move ? silent : 0) | (action == FileAction.Delete ? recycle | warnIfPermanent : 0) |
                (duplicate ? renameOnCollision : 0));
            var folder = action is FileAction.Copy or FileAction.Move ? Item(target) : null;
            foreach (var path in paths)
            {
                if (action == FileAction.Move && Path.GetRelativePath(Path.GetDirectoryName(path)!, target) == ".")
                    continue;
                var item = Item(path);
                switch (action)
                {
                    case FileAction.Copy: op.CopyItem(item, folder!, null, 0); break;
                    case FileAction.Move: op.MoveItem(item, folder!, null, 0); break;
                    case FileAction.Delete: op.DeleteItem(item, 0); break;
                    case FileAction.Rename: op.RenameItem(item, target, 0); break;
                }
            }
            // The destination is the only queued shell item if every source was already there.
            if (action == FileAction.Move && items.Count == 1)
                throw new IOException("所选项目已在此文件夹中，未移动。请粘贴到其他文件夹。");
            op.PerformOperations();
            op.GetAnyOperationsAborted(out bool aborted);
            if (aborted) throw new OperationCanceledException("操作已取消或部分项目未完成。");
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80270000)) // COPYENGINE_E_USER_CANCELLED
        {
            throw new OperationCanceledException("操作已取消，请核对已完成的项目。", ex);
        }
        finally
        {
            Marshal.ReleaseComObject(op);
            foreach (var item in items) Marshal.ReleaseComObject(item);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, nint context, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem { }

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
        void RenameItem([MarshalAs(UnmanagedType.Interface)] IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink);
        void RenameItems();
        void MoveItem([MarshalAs(UnmanagedType.Interface)] IShellItem item, [MarshalAs(UnmanagedType.Interface)] IShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? name, nint sink);
        void MoveItems();
        void CopyItem([MarshalAs(UnmanagedType.Interface)] IShellItem item, [MarshalAs(UnmanagedType.Interface)] IShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? name, nint sink);
        void CopyItems();
        void DeleteItem([MarshalAs(UnmanagedType.Interface)] IShellItem item, nint sink);
        void DeleteItems();
        void NewItem();
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
