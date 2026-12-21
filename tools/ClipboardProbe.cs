using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Mika;

// Read only a private IDataObject passed by the isolated test host. Never open
// the interactive clipboard, even when a data format is missing.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static class ClipboardProbe
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint DragQueryFileW(nint drop, uint item, StringBuilder? name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterClipboardFormatW(string name);
    [DllImport("ole32.dll")]
    static extern void ReleaseStgMedium(ref STGMEDIUM value);
    [DllImport("kernel32.dll")]
    static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")]
    static extern bool GlobalUnlock(nint handle);

    internal static void Verify(IDataObject data, string[] paths, bool move)
    {
        var effectFormat = unchecked((short)RegisterClipboardFormatW("Preferred DropEffect"));
        var enumerator = data.EnumFormatEtc(DATADIR.DATADIR_GET);
        var formats = new HashSet<short>();
        var next = new FORMATETC[1];
        var count = new int[1];
        try
        {
            while (enumerator.Next(1, next, count) == 0) formats.Add(next[0].cfFormat);
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        if (!formats.Contains(15) || !formats.Contains(effectFormat)) throw new IOException("missing OLE formats");
        var format = new FORMATETC { cfFormat = 15, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        data.GetData(ref format, out var files);
        try
        {
            if (DragQueryFileW(files.unionmember, uint.MaxValue, null, 0) != paths.Length)
                throw new IOException("invalid file count");
            var name = new StringBuilder(512);
            for (uint i = 0; i < paths.Length; i++)
            {
                name.Clear();
                name.EnsureCapacity(paths[i].Length + 1);
                if (DragQueryFileW(files.unionmember, i, name, name.Capacity) != paths[i].Length ||
                    name.ToString() != paths[i]) throw new IOException("invalid paths");
            }
        }
        finally { ReleaseStgMedium(ref files); }
        format.cfFormat = effectFormat;
        data.GetData(ref format, out var effect);
        try
        {
            var pointer = GlobalLock(effect.unionmember);
            if (pointer == 0) throw new IOException("cannot read drop effect");
            try { if (Marshal.ReadInt32(pointer) != (move ? 2 : 1)) throw new IOException("wrong drop effect"); }
            finally { GlobalUnlock(effect.unionmember); }
        }
        finally { ReleaseStgMedium(ref effect); }
    }
}
