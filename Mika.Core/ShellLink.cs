using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using static Mika.Core.UiText;

namespace Mika.Core;

[SupportedOSPlatform("windows")]
public static class ShellLink
{
    static readonly Guid linkClass = new("00021401-0000-0000-C000-000000000046");

    [DllImport("ole32.dll", PreserveSig = false)]
    static extern void CreateStreamOnHGlobal(nint memory, [MarshalAs(UnmanagedType.Bool)] bool release, out IStream stream);

    [ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPersistStream
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load(IStream input);
        void Save(IStream output, [MarshalAs(UnmanagedType.Bool)] bool clearDirty);
        void GetSizeMax(out long size);
    }

    // Unused members preserve the SDK's IShellLinkW vtable order. Never
    // resolve or invoke a link just to read its stored file path.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, nint data, uint flags);
        void GetIDList();
        void SetIDList();
        void GetDescription();
        void SetDescription();
        void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments();
        void SetArguments();
        void GetHotkey();
        void SetHotkey();
        void GetShowCmd();
        void SetShowCmd();
        void GetIconLocation();
        void SetIconLocation();
        void SetRelativePath();
        void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    static IShellLink NewLink() =>
        (IShellLink)Activator.CreateInstance(Type.GetTypeFromCLSID(linkClass, true)!)!;

    static string StoredPath(IShellLink link)
    {
        const uint rawPath = 4;
        var text = new StringBuilder(32768);
        link.GetPath(text, text.Capacity, 0, rawPath);
        var path = text.ToString();
        return Path.IsPathFullyQualified(path) ? path : Environment.ExpandEnvironmentVariables(path);
    }

    static byte[] Serialize(Entry row)
    {
        var link = NewLink();
        try
        {
            link.SetPath(row.Path);
            link.SetWorkingDirectory(row.Location);
            CreateStreamOnHGlobal(0, true, out var stream);
            try
            {
                ((IPersistStream)link).Save(stream, true);
                stream.Stat(out var stat, 1);
                var bytes = new byte[checked((int)stat.cbSize)];
                stream.Seek(0, 0, 0);
                stream.Read(bytes, bytes.Length, 0);
                stream.Seek(0, 0, 0);
                var check = NewLink();
                try
                {
                    ((IPersistStream)check).Load(stream);
                    if (!string.Equals(StoredPath(check), row.Path, StringComparison.OrdinalIgnoreCase))
                        throw new IOException(T("无法验证快捷方式目标。"));
                }
                finally { Marshal.FinalReleaseComObject(check); }
                return bytes;
            }
            finally { Marshal.FinalReleaseComObject(stream); }
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    static string FitName(string stem, string ending)
    {
        int room = 255 - ending.Length;
        if (stem.Length > room)
        {
            int cut = Array.FindLast(System.Globalization.StringInfo.ParseCombiningCharacters(stem), i => i <= room);
            if (cut == 0) throw new PathTooLongException(T("名称不能超过 255 个字符。"));
            stem = stem[..cut];
        }
        return stem + ending;
    }

    public static string Suggestion(Entry row) => FitName(row.Name, " - " + T("快捷方式") + ".lnk");

    public static string Create(Entry row, string name) => Create(row, name, row.Location, false, default);

    public static string CreateIn(Entry row, string directory, CancellationToken token = default)
    {
        var stem = row.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ?
            Path.GetFileNameWithoutExtension(row.Name) : row.Name;
        return Create(row, FitName(stem.Length > 0 ? stem : T("快捷方式"), ".lnk"), directory, true, token);
    }

    static string Create(Entry row, string name, string directory, bool number, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!LocalFiles.ValidName(name)) throw new IOException(T("请输入有效名称，不能包含路径。"));
        if (!name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) name += ".lnk";
        if (name.Length > 255) throw new IOException(T("名称不能超过 255 个字符。"));
        TreeScan.CheckDirectory(directory);
        using var parent = TransferJob.OpenItem(directory, 0, FileShare.ReadWrite);
        if (!Path.IsPathFullyQualified(row.Path) || !Path.Exists(row.Path)) throw new FileNotFoundException(row.Path);
        using var source = TransferJob.OpenItem(row.Path, 0, FileShare.ReadWrite);
        if (TransferJob.ReadBasic(source).Attributes.HasFlag(FileAttributes.Directory) != row.Folder)
            throw new IOException(T("无法验证快捷方式目标。"));
        var requested = Path.Combine(directory, name);
        if (!number && Path.Exists(requested)) throw new IOException(T("同名项目已存在，请换一个名称。"));
        var bytes = Serialize(row);
        var temp = Path.Combine(directory, $".mika-{Guid.NewGuid():N}.part");
        using var output = TransferJob.CreateTemporary(temp);
        try
        {
            output.Write(bytes);
            output.Flush();
            output.Position = 0;
            var saved = new byte[bytes.Length];
            output.ReadExactly(saved);
            if (!saved.AsSpan().SequenceEqual(bytes) || output.Length != bytes.Length)
                throw new IOException(T("文件副本校验失败。"));
            string path = requested;
            Dictionary<(string Path, bool Directory), int>? suffixes = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                TransferJob.CheckTemporary(output, temp);
                if (FileRename.Try(output.SafeFileHandle, path, out var error)) return path;
                if (!number || !Path.Exists(path))
                {
                    var cause = new Win32Exception(error);
                    throw new IOException(cause.Message, cause);
                }
                path = TransferJob.NumberedPath(requested, token, counters: suffixes ??= []);
            }
        }
        catch (Exception error)
        {
            try
            {
                TransferJob.CheckTemporary(output, temp);
                TransferJob.DiscardTemporary(output.SafeFileHandle);
            }
            catch (Exception cleanup)
            {
                throw new IOException(F("未能清理全部临时项目，请检查：{0}", temp), new AggregateException(error, cleanup));
            }
            throw;
        }
    }

    public static string? Target(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
        var link = NewLink();
        try
        {
            ((IPersistFile)link).Load(path, 0);
            var target = StoredPath(link);
            return Path.IsPathFullyQualified(target) ? target : null;
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }
}
