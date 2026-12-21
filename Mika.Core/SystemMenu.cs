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
        void ParseDisplayName(nint owner, nint context, [MarshalAs(UnmanagedType.LPWStr)] string name,
            nint eaten, out nint id, nint attributes);
        void EnumObjects();
        void BindToObject();
        void BindToStorage();
        void CompareIDs();
        void CreateViewObject();
        void GetAttributesOf();
        void GetUIObjectOf(nint owner, uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] children, in Guid iid, nint reserved,
            [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        void InvokeCommand(ref Command command);
        [PreserveSig] int GetCommandString(nuint id, uint flags, nint reserved,
            [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, uint capacity);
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

    public static Task<bool> ShowAsync(nint owner, string[] paths, bool extended) =>
        ShowAsync(owner, paths, extended, null);

    // The callback runs on the menu STA. Dispatch the captured verb on the UI thread after awaiting.
    public static Task<bool> ShowAsync(nint owner, string[] paths, bool extended, Action<string>? fileCommand) =>
        ShowAsync(owner, paths, extended, fileCommand, default);

    public static Task<bool> ShowAsync(nint owner, string[] paths, bool extended, Action<string>? fileCommand,
        CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<bool>(token);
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
                        token.ThrowIfCancellationRequested();
                        if (GetForegroundWindow() != owner || !SetForegroundWindow(window)) return 0;
                        try { return Track(window, menu, context, point); }
                        finally
                        {
                            if (GetForegroundWindow() == window) SetForegroundWindow(owner);
                        }
                    }, fileCommand, token);
                    done.SetResult(selected > 0);
                }
                finally { DestroyWindow(window); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { done.SetCanceled(token); }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true, Name = "Mika.SystemMenu" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    internal static int Build(nint owner, string[] paths, bool extended, bool show)
        => Build(owner, paths, extended, show, null);

    internal static string? FileVerb(string verb)
    {
        if (verb.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase)) verb = verb[8..];
        return verb.ToLowerInvariant() switch
        {
            "copy" or "cut" or "paste" or "delete" or "rename" or "copyto" or "moveto" or "undo" or "redo" or "properties"
                => verb.ToLowerInvariant(),
            _ => null
        };
    }

    // GetUIObjectOf supports both the context menu and a shell data object
    // for the same ordered selection. The caller owns the returned interface.
    internal static TInterface SelectionObject<TInterface>(nint owner, string[] paths,
        CancellationToken token = default) where TInterface : class
    {
        token.ThrowIfCancellationRequested();
        string? directory = paths.Length == 0 ? null : Path.GetDirectoryName(paths[0]);
        // The span overload avoids allocating a directory string per item. Keep
        // normal Windows separator normalization for paths written with '/'.
        bool SameParent(string path) => Path.GetDirectoryName(path.AsSpan()).SequenceEqual(directory) ||
            Path.GetDirectoryName(path) == directory;
        if (directory == null || paths.Any(p => !Path.IsPathFullyQualified(p) || p.Contains('\0') ||
            !SameParent(p) || Path.GetFileName(p.AsSpan()) is "" or "." or ".."))
            throw new IOException(T("系统菜单需要同一文件夹中的项目。"));
        nint first = 0;
        var children = new nint[paths.Length];
        IShellFolder? parent = null;
        try
        {
            // The first child points into its absolute PIDL. The others are owned
            // relative PIDLs, all parsed by this same folder on the menu STA.
            token.ThrowIfCancellationRequested();
            SHParseDisplayName(paths[0], 0, out first, 0, 0);
            SHBindToParent(first, typeof(IShellFolder).GUID, out parent, out children[0]);
            for (int i = 1; i < paths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                parent.ParseDisplayName(0, 0, Path.GetFileName(paths[i]), 0, out children[i], 0);
                if (children[i] == 0 || Marshal.ReadInt16(children[i]) == 0 || ILFindLastID(children[i]) != children[i])
                    throw new IOException(T("系统菜单需要同一文件夹中的项目。"));
            }
            token.ThrowIfCancellationRequested();
            parent.GetUIObjectOf(owner, (uint)children.Length, children, typeof(TInterface).GUID, 0, out var selection);
            return (TInterface)selection;
        }
        finally
        {
            if (parent != null) Marshal.ReleaseComObject(parent);
            for (int i = 1; i < children.Length; i++) Marshal.FreeCoTaskMem(children[i]);
            Marshal.FreeCoTaskMem(first);
        }
    }

    static int Build(nint owner, string[] paths, bool extended, bool show, Func<nint, IContextMenu, int>? track,
        Action<string>? fileCommand = null, CancellationToken token = default)
    {
        var context = SelectionObject<IContextMenu>(owner, paths, token);
        nint menu = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            menu = CreatePopupMenu();
            if (menu == 0) throw new Win32Exception();
            int count = context.QueryContextMenu(menu, 0, 1, 0x7fff, extended ? 0x100u : 0);
            token.ThrowIfCancellationRequested();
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
            token.ThrowIfCancellationRequested();
            if (selected > 0 && selected <= count)
            {
                if (fileCommand != null)
                {
                    const uint verbW = 4;
                    var name = new System.Text.StringBuilder(256);
                    if (context.GetCommandString((nuint)(selected - 1), verbW, 0, name, (uint)name.Capacity) == 0 &&
                        FileVerb(name.ToString()) is { } verb)
                    {
                        fileCommand(verb);
                        return selected;
                    }
                }
                var command = new Command { Size = (uint)Marshal.SizeOf<Command>(), Owner = owner, Verb = selected - 1, Show = 1 };
                token.ThrowIfCancellationRequested();
                context.InvokeCommand(ref command);
            }
            return selected;
        }
        finally
        {
            if (menu != 0) DestroyMenu(menu);
            Marshal.ReleaseComObject(context);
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
