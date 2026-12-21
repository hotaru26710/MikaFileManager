using static Mika.Core.UiText;
using System.Runtime.InteropServices;

namespace Mika.Core;

public static partial class ShellFiles
{
    const uint fileSystemPath = 0x80058000; // SIGDN_FILESYSPATH

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct PropertyKey { public Guid Format; public uint Id; }

    [DllImport("propsys.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    static extern void PSGetPropertyKeyFromName(string name, out PropertyKey key);

    static class Keys
    {
        static PropertyKey Get(string name)
        {
            PSGetPropertyKeyFromName(name, out var key);
            return key;
        }
        internal static readonly PropertyKey Name = Get("System.FileName");
        internal static readonly PropertyKey Parent = Get("System.Recycle.DeletedFrom");
        internal static readonly PropertyKey Deleted = Get("System.Recycle.DateDeleted");
        internal static readonly PropertyKey Modified = Get("System.DateModified");
        internal static readonly PropertyKey Size = Get("System.Size");
    }

    [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumShellItems
    {
        [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched);
    }

    [ComImport, Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem2
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName();
        void GetAttributes();
        void Compare();
        void GetPropertyStore();
        void GetPropertyStoreWithCreateObject();
        void GetPropertyStoreForKeys();
        void GetPropertyDescriptionList();
        void Update();
        void GetProperty();
        void GetCLSID();
        [PreserveSig] int GetFileTime(in PropertyKey key, out long time);
        void GetInt32();
        [PreserveSig] int GetString(in PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string? value);
        void GetUInt32();
        [PreserveSig] int GetUInt64(in PropertyKey key, out ulong value);
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHGetKnownFolderItem(in Guid id, uint flags, nint token, in Guid iid, out IShellItem folder);

    static DateTime? Time(IShellItem2 item, PropertyKey key) =>
        item.GetFileTime(key, out long ticks) == 0 && ticks > 0 ? DateTime.FromFileTime(ticks) : null;

    public static Task<Entry[]> ReadBinAsync(CancellationToken token = default) => WithBin(items =>
    {
        var rows = new List<Entry>();
        const uint folder = 0x20000000; // SFGAO_FOLDER
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var properties = (IShellItem2)item;
            if (properties.GetString(Keys.Parent, out var parent) != 0 || string.IsNullOrEmpty(parent) ||
                properties.GetString(Keys.Name, out var name) != 0 || string.IsNullOrEmpty(name)) continue;
            item.GetDisplayName(fileSystemPath, out var path);
            item.GetAttributes(folder, out uint attributes);
            long? size = properties.GetUInt64(Keys.Size, out var value) == 0 && value <= long.MaxValue ? (long)value : null;
            rows.Add(new Entry(path, (attributes & folder) != 0, "", Time(properties, Keys.Modified), size)
            {
                OriginalPath = Path.Combine(parent, name),
                Deleted = Time(properties, Keys.Deleted)
            });
        }
        return rows.ToArray();
    }, token);

    public static Task RestoreAsync(Entry[] rows, string? destination) => ChangeBin(rows, destination, false, null);

    public static Task PurgeAsync(Entry[] rows, IProgress<int>? progress = null) => ChangeBin(rows, null, true, progress);

    public static Task PurgeAsync(DeletionPlan plan, IProgress<int>? progress = null) =>
        ChangeBin(plan.Recycled ?? throw new IOException(T("回收站内容已变化，请刷新")), null, true, progress, plan);

    static Task ChangeBin(Entry[] rows, string? destination, bool purge, IProgress<int>? progress,
        DeletionPlan? plan = null) => WithBin(items =>
    {
        if (rows.Length == 0) throw new IOException(T("项目已不在回收站"));
        if (purge)
        {
            plan ??= DeletionPlan.Capture(rows);
            if (plan.Recycled == null) throw new IOException(T("回收站内容已变化，请刷新"));
            plan.VerifyAll();
        }
        var guard = new DeleteGuard(false, progress, purge ? raw => CheckDeletion(raw, plan!.BeforeDelete) : null);
        var pending = rows.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
            new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!)!;
        try
        {
            op.SetOperationFlags(noDialogs | (purge ? 0u : 0x8)); // Keep both on restore.
            foreach (var item in items)
            {
                item.GetDisplayName(fileSystemPath, out string path);
                if (!pending.Remove(path, out var row)) continue;
                var properties = (IShellItem2)item;
                properties.GetString(Keys.Name, out var name);
                properties.GetString(Keys.Parent, out var parent);
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(parent) ||
                    Path.Combine(parent, name) != row.OriginalPath || name != Path.GetFileName(name))
                    throw new IOException(T("回收站内容已变化，请刷新"));
                // The enumerated namespace item carries the recycle metadata.
                if (purge) op.DeleteItem(item, guard);
                else
                {
                    var target = destination ?? parent;
                    if (destination == null) Directory.CreateDirectory(target);
                    var iid = typeof(IShellItem).GUID;
                    SHCreateItemFromParsingName(target, 0, ref iid, out var folder);
                    try { op.MoveItem(item, folder, name, 0); }
                    finally { Marshal.ReleaseComObject(folder); }
                }
                if (pending.Count == 0) break;
            }
            if (pending.Count != 0) throw new IOException(T("项目已不在回收站"));
            op.PerformOperations();
            op.GetAnyOperationsAborted(out bool aborted);
            if (guard.Rejection != null) throw new IOException(guard.Rejection.Message, guard.Rejection);
            Marshal.ThrowExceptionForHR(guard.Failure);
            if (aborted || rows.Any(e => Path.Exists(e.Path)))
                throw new IOException(purge ? F("已删除 {0} / {1} 项，请检查剩余项目。", guard.Completed, rows.Length)
                    : T("部分项目未能恢复"));
            return true;
        }
        catch (COMException) when (guard.Rejection != null)
        {
            throw new IOException(guard.Rejection.Message, guard.Rejection);
        }
        finally { Marshal.ReleaseComObject(op); }
    });

    // Each call owns the namespace, enumerator and items in one STA. Do not share
    // late-bound Shell.Application objects or release a wrapper used on a different thread.
    static IEnumerable<IShellItem> EnumerateBin()
    {
        Guid recycle = new("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
        Guid enumerate = new("94F60519-2850-4924-AA5A-D15E84868039");
        SHGetKnownFolderItem(recycle, 0, 0, typeof(IShellItem).GUID, out var folder);
        try
        {
            folder.BindToHandler(0, enumerate, typeof(IEnumShellItems).GUID, out var items);
            try
            {
                while (true)
                {
                    int result = items.Next(1, out var item, out var fetched);
                    Marshal.ThrowExceptionForHR(result);
                    if (fetched == 0) yield break;
                    try { yield return item; }
                    finally { Marshal.ReleaseComObject(item); }
                }
            }
            finally { Marshal.ReleaseComObject(items); }
        }
        finally { Marshal.ReleaseComObject(folder); }
    }

    static readonly SemaphoreSlim binSlots = new(2);

    static async Task<T> WithBin<T>(Func<IEnumerable<IShellItem>, T> action, CancellationToken token = default)
    {
        await binSlots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { token.ThrowIfCancellationRequested(); done.SetResult(action(EnumerateBin())); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { done.SetCanceled(token); }
                catch (Exception ex) { done.SetException(ex); }
            });
            thread.IsBackground = token.CanBeCanceled;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return await done.Task.ConfigureAwait(false);
        }
        finally { binSlots.Release(); }
    }
}
