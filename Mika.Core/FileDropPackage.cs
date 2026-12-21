using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace Mika.Core;

// Windows desktop file clipboard. Build both formats completely before publishing.
[SupportedOSPlatform("windows")]
public sealed class FileDropPackage : IDisposable
{
    const short FileDrop = 15; // CF_HDROP
    const int Header = 20; // DROPFILES has the same layout in 32- and 64-bit processes.
    readonly IDataObject data;
    readonly short actionFormat;
    bool disposed, published;

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHCreateDataObject(nint parent, uint count, nint children, nint inner,
        in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IDataObject data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")]
    static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")]
    static extern nint GlobalFree(nint handle);

    [DllImport("ole32.dll")]
    static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject value);
    [DllImport("ole32.dll")]
    static extern int OleIsCurrentClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject value);
    [DllImport("ole32.dll")]
    static extern int OleFlushClipboard();

    [DllImport("ole32.dll")]
    static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")]
    static extern void OleUninitialize();

    public bool IsCurrent => published && !disposed && OleIsCurrentClipboard(data) == 0;

    // Publish, check ownership and release on the same UI apartment. Flush only
    // our own object when the last window closes, never another app's data.
    public void Publish()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (published) throw new InvalidOperationException();
        Marshal.ThrowExceptionForHR(OleInitialize(0));
        try
        {
            Marshal.ThrowExceptionForHR(OleSetClipboard(data));
            published = true;
        }
        catch { OleUninitialize(); throw; }
    }

    public void Flush()
    {
        if (IsCurrent) Marshal.ThrowExceptionForHR(OleFlushClipboard());
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    static extern void SHParseDisplayName(string path, nint context, out nint pidl, uint flags, nint attributes);
    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern uint ILGetSize(nint pidl);

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellFolder
    {
        void ParseDisplayName(nint owner, nint context, [MarshalAs(UnmanagedType.LPWStr)] string name,
            nint eaten, out nint id, nint attributes);
    }

    [DllImport("shell32.dll", ExactSpelling = true, PreserveSig = false)]
    static extern void SHBindToObject(nint parent, nint id, nint context, in Guid iid, out IShellFolder folder);

    // CIDA stores offsets from the start of the block. Bind the common parent once.
    // Mixed selections use the desktop's empty PIDL and absolute children.
    static byte[] ShellIds(string[] paths, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        var offsets = new int[paths.Length + 1];
        offsets[0] = checked((offsets.Length + 1) * 4);
        buffer.Position = offsets[0];
        void Append(nint pidl)
        {
            int size = checked((int)ILGetSize(pidl));
            if (size <= 2) throw new IOException("PIDL");
            int length = checked((size + 3) & ~3);
            buffer.SetLength(buffer.Position + length);
            Marshal.Copy(pidl, buffer.GetBuffer(), (int)buffer.Position, size);
            buffer.Position += length;
        }

        string? parent = Path.GetDirectoryName(paths[0]);
        IShellFolder? folder = null;
        try
        {
            if (parent != null && paths.All(p => Path.GetDirectoryName(p) == parent))
            {
                SHParseDisplayName(parent, 0, out var parentId, 0, 0);
                try
                {
                    Append(parentId);
                    SHBindToObject(0, parentId, 0, typeof(IShellFolder).GUID, out folder);
                }
                finally { Marshal.FreeCoTaskMem(parentId); }
            }
            else writer.Write(0);
            for (int i = 0; i < paths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                offsets[i + 1] = checked((int)buffer.Position);
                nint pidl;
                if (folder == null) SHParseDisplayName(paths[i], 0, out pidl, 0, 0);
                else folder.ParseDisplayName(0, 0, Path.GetFileName(paths[i]), 0, out pidl, 0);
                try { Append(pidl); }
                finally { Marshal.FreeCoTaskMem(pidl); }
            }
        }
        finally { if (folder != null) Marshal.ReleaseComObject(folder); }
        buffer.Position = 0;
        writer.Write(paths.Length);
        foreach (int offset in offsets) writer.Write(offset);
        return buffer.ToArray();
    }

    public static async Task<FileDropPackage> CreateAsync(string[] paths, bool move, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        paths = (string[])paths.Clone();
        Validate(paths);
        var ids = await Task.Run(() => ShellIds(paths, token), token);
        token.ThrowIfCancellationRequested();
        return new FileDropPackage(paths, move, ids);
    }

    static int Validate(string[] paths)
    {
        if (paths.Length == 0) throw new ArgumentException(nameof(paths));
        int chars = 1;
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0')) throw new ArgumentException(nameof(paths));
            chars = checked(chars + path.Length + 1);
        }
        return chars;
    }

    internal FileDropPackage(string[] paths, bool move, byte[]? ids = null)
    {
        int chars = Validate(paths);
        var bytes = new byte[checked(Header + chars * 2)];
        bytes[0] = Header;
        bytes[16] = 1; // fWide
        var names = MemoryMarshal.Cast<byte, char>(bytes.AsSpan(Header));
        foreach (var path in paths)
        {
            path.AsSpan().CopyTo(names);
            names = names[(path.Length + 1)..];
        }
        actionFormat = unchecked((short)RegisterClipboardFormatW("Preferred DropEffect"));
        if (actionFormat == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        SHCreateDataObject(0, 0, 0, 0, typeof(IDataObject).GUID, out data);
        try
        {
            if (ids != null)
            {
                short format = unchecked((short)RegisterClipboardFormatW("Shell IDList Array"));
                if (format == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                Put(format, ids);
            }
            Put(FileDrop, bytes);
            Put(actionFormat, BitConverter.GetBytes(move ? 2 : 1));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    static FORMATETC Format(short kind) => new()
    {
        cfFormat = kind, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL
    };

    void Put(short kind, byte[] bytes)
    {
        nint memory = GlobalAlloc(0x42, (nuint)bytes.Length);
        if (memory == 0) throw new OutOfMemoryException();
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            var medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = memory };
            var format = Format(kind);
            data.SetData(ref format, ref medium, true);
            memory = 0; // IDataObject owns this HGLOBAL.
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Marshal.ReleaseComObject(data);
        if (published) OleUninitialize();
    }

    public IDataObject Data => data;
}
