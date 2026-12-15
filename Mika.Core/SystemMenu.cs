using static Mika.Core.UiText;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mika.Core;

[SupportedOSPlatform("windows")]
public static class SystemMenu
{
    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellFolder
    {
        void ParseDisplayName();
        void EnumObjects();
        void BindToObject();
        void BindToStorage();
        void CompareIDs();
        void CreateViewObject();
        void GetAttributesOf();
        void GetUIObjectOf(nint owner, uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] children, in Guid iid, nint reserved,
            [MarshalAs(UnmanagedType.Interface)] out IContextMenu result);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        void InvokeCommand(ref Command command);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu2
    {
        void QueryContextMenu();
        void InvokeCommand();
        void GetCommandString();
        [PreserveSig] int HandleMenuMsg(uint message, nuint wParam, nint lParam);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu3
    {
        void QueryContextMenu();
        void InvokeCommand();
        void GetCommandString();
        void HandleMenuMsg();
        [PreserveSig] int HandleMenuMsg2(uint message, nuint wParam, nint lParam, out nint result);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Command
    {
        public uint Size, Mask;
        public nint Owner, Verb, Parameters, Directory;
        public int Show;
        public uint HotKey;
        public nint Icon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    static extern void SHParseDisplayName(string path, nint context, out nint id, uint flags, nint attributes);
    [DllImport("shell32.dll", ExactSpelling = true, PreserveSig = false)]
    static extern void SHBindToParent(nint id, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellFolder parent, out nint child);
    [DllImport("shell32.dll")] static extern nint ILFindLastID(nint id);
    [DllImport("user32.dll", SetLastError = true)] static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    delegate nint MenuProc(nint hwnd, uint msg, nuint wp, nint lp, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hwnd, MenuProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint hwnd, MenuProc proc, nuint id);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wp, nint lp);

    public static bool Show(nint owner, string[] paths, bool extended) => Build(owner, paths, extended, true) > 0;

    public static Task<bool> ShowAsync(nint owner, string[] paths, bool extended)
    {
        if (!GetCursorPos(out var point)) throw new Win32Exception();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Shell extensions can block. Keep COM, the menu loop and its subclass on one
        // STA with its own window, independent of the WinUI thread's input queue.
        var thread = new Thread(() =>
        {
            try
            {
                var window = CreateWindowEx(0x80, "STATIC", "Mika.SystemMenu", 0x80000000,
                    point.X, point.Y, 0, 0, 0, 0, 0, 0);
                if (window == 0) throw new Win32Exception();
                try
                {
                    int selected = Build(window, paths, extended, true, (menu, context) =>
                    {
                        if (GetForegroundWindow() != owner || !SetForegroundWindow(window)) return 0;
                        try { return Track(window, menu, context, point); }
                        finally
                        {
                            if (GetForegroundWindow() == window) SetForegroundWindow(owner);
                        }
                    });
                    done.SetResult(selected > 0);
                }
                finally { DestroyWindow(window); }
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true, Name = "Mika.SystemMenu" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    internal static int Build(nint owner, string[] paths, bool extended, bool show)
        => Build(owner, paths, extended, show, null);

    static int Build(nint owner, string[] paths, bool extended, bool show, Func<nint, IContextMenu, int>? track)
    {
        if (paths.Length == 0 || paths.Any(p => !Path.IsPathFullyQualified(p) ||
            Path.GetDirectoryName(p) == null || Path.GetDirectoryName(p) != Path.GetDirectoryName(paths[0])))
            throw new IOException(T("系统菜单需要同一文件夹中的项目。"));
        var ids = new nint[paths.Length];
        var children = new nint[paths.Length];
        IShellFolder? parent = null;
        IContextMenu? context = null;
        nint menu = 0;
        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                SHParseDisplayName(paths[i], 0, out ids[i], 0, 0);
                if (i == 0) SHBindToParent(ids[i], typeof(IShellFolder).GUID, out parent, out children[i]);
                else children[i] = ILFindLastID(ids[i]);
            }
            parent!.GetUIObjectOf(owner, (uint)children.Length, children, typeof(IContextMenu).GUID, 0, out context);
            menu = CreatePopupMenu();
            if (menu == 0) throw new Win32Exception();
            int count = context.QueryContextMenu(menu, 0, 1, 0x7fff, extended ? 0x100u : 0);
            Marshal.ThrowExceptionForHR(count);
            if (!show) return count;
            if (count == 0) throw new IOException(T("此选择没有系统菜单命令。"));
            int selected;
            if (track != null) selected = track(menu, context);
            else
            {
                if (!GetCursorPos(out var point)) throw new Win32Exception();
                selected = Track(owner, menu, context, point);
            }
            if (selected > 0 && selected <= count)
            {
                var command = new Command { Size = (uint)Marshal.SizeOf<Command>(), Owner = owner, Verb = selected - 1, Show = 1 };
                context.InvokeCommand(ref command);
            }
            return selected;
        }
        finally
        {
            if (menu != 0) DestroyMenu(menu);
            if (context != null) Marshal.ReleaseComObject(context);
            if (parent != null) Marshal.ReleaseComObject(parent);
            foreach (var id in ids) Marshal.FreeCoTaskMem(id);
        }
    }

    static int Track(nint owner, nint menu, IContextMenu context, Point point)
    {
        // Shell extensions populate cascades and draw custom items through the owner window.
        var v3 = context as IContextMenu3;
        var v2 = context as IContextMenu2;
        MenuProc proc = (hwnd, msg, wp, lp, _, _) =>
        {
            if (msg is 0x117 or 0x2B or 0x2C or 0x120)
            {
                try
                {
                    if (v3 != null && v3.HandleMenuMsg2(msg, wp, lp, out var result) == 0) return result;
                    if (v3 == null && v2 != null && msg != 0x120 && v2.HandleMenuMsg(msg, wp, lp) == 0)
                        return msg == 0x117 ? 0 : 1;
                }
                catch (COMException ex) { System.Diagnostics.Trace.TraceWarning("系统菜单扩展未响应：{0}", ex.Message); }
            }
            return DefSubclassProc(hwnd, msg, wp, lp);
        };
        if (!SetWindowSubclass(owner, proc, 1, 0)) throw new IOException(T("无法连接系统菜单与当前窗口。"));
        try { return TrackPopupMenuEx(menu, 0x102, point.X, point.Y, owner, 0); }
        finally { RemoveWindowSubclass(owner, proc, 1); }
    }
}
