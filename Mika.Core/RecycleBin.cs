using static Mika.Core.UiText;
using System.Runtime.InteropServices;

namespace Mika.Core;

public static partial class ShellFiles
{
    // Shell automation returns UTC values as unspecified COM DATEs.
    static DateTime? LocalTime(object? value) => value is DateTime date
        ? DateTime.SpecifyKind(date, DateTimeKind.Utc).ToLocalTime() : null;

    public static Task<Entry[]> ReadBinAsync() => WithBin(items =>
    {
        var rows = new List<Entry>();
        foreach (dynamic item in items)
        {
            string? parent = item.ExtendedProperty("System.Recycle.DeletedFrom");
            string? name = item.ExtendedProperty("System.FileName");
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name)) continue;
            object? size = item.ExtendedProperty("System.Size");
            rows.Add(new Entry((string)item.Path, (bool)item.IsFolder, "",
                LocalTime((object?)item.ExtendedProperty("System.DateModified")), size == null ? null : Convert.ToInt64(size))
            {
                OriginalPath = Path.Combine(parent, name),
                Deleted = LocalTime((object?)item.ExtendedProperty("System.Recycle.DateDeleted"))
            });
        }
        return rows.ToArray();
    });

    public static Task RestoreAsync(Entry[] rows, string? destination) => WithBin(items =>
    {
        var pending = rows.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
            new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!)!;
        try
        {
            op.SetOperationFlags(0x4 | 0x8 | 0x10 | 0x200 | 0x400); // silent, keep both, no dialogs
            foreach (dynamic item in items)
            {
                if (!pending.Remove((string)item.Path, out var row)) continue;
                string name = item.ExtendedProperty("System.FileName");
                string parent = item.ExtendedProperty("System.Recycle.DeletedFrom");
                if (Path.Combine(parent, name) != row.OriginalPath || name != Path.GetFileName(name))
                    throw new IOException(T("回收站内容已变化，请刷新"));
                var target = destination ?? parent;
                if (destination == null) Directory.CreateDirectory(target);
                var iid = typeof(IShellItem).GUID;
                SHCreateItemFromParsingName(target, 0, ref iid, out var folder);
                // The namespace PIDL retains recycle metadata, unlike the physical $R path.
                SHGetIDListFromObject((object)item, out var pidl);
                try
                {
                    SHCreateItemFromIDList(pidl, ref iid, out var source);
                    op.MoveItem(source, folder, name, 0);
                }
                finally { Marshal.FreeCoTaskMem(pidl); }
                if (pending.Count == 0) break;
            }
            if (pending.Count != 0) throw new IOException(T("项目已不在回收站"));
            op.PerformOperations();
            op.GetAnyOperationsAborted(out bool aborted);
            if (aborted || rows.Any(e => Path.Exists(e.Path))) throw new IOException(T("部分项目未能恢复"));
            return true;
        }
        finally { Marshal.ReleaseComObject(op); }
    });

    static Task<T> WithBin<T>(Func<System.Collections.IEnumerable,T> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
                done.SetResult(action((System.Collections.IEnumerable)shell.NameSpace(10).Items()));
            }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out nint pidl);

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHCreateItemFromIDList(nint pidl, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
}
