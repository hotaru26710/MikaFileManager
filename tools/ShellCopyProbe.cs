using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Mika;

// Test host only. This synchronous Shell operation never runs in the production app.
static class ShellCopyProbe
{
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem { }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, nint context, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow();
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        void MoveItem();
        void MoveItems();
        void CopyItem();
        void CopyItems([MarshalAs(UnmanagedType.IUnknown)] object source, [MarshalAs(UnmanagedType.Interface)] IShellItem folder);
        void DeleteItem();
        void DeleteItems();
        void NewItem();
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    internal static double Copy(IDataObject data, string target)
    {
        const uint noDialogs = 0x4 | 0x10 | 0x200 | 0x400 | 0x2000 | 0x100000;
        const uint renameOnCollision = 0x8;
        if (Path.GetDirectoryName(target) != Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) ||
            !Path.GetFileName(target).StartsWith("shell-", StringComparison.Ordinal) ||
            File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint) ||
            Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException("expected new empty shell test folder");
        var clock = Stopwatch.StartNew();
        var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!;
        var op = (IFileOperation)Activator.CreateInstance(type)!;
        try
        {
            op.SetOperationFlags(noDialogs | renameOnCollision);
            SHCreateItemFromParsingName(target, 0, typeof(IShellItem).GUID, out var folder);
            try
            {
                op.CopyItems(data, folder);
                op.PerformOperations();
                op.GetAnyOperationsAborted(out bool aborted);
                if (aborted) throw new IOException("Shell copy aborted");
            }
            finally { Marshal.ReleaseComObject(folder); }
        }
        finally { Marshal.ReleaseComObject(op); }
        return clock.Elapsed.TotalMilliseconds;
    }
}
