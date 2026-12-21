using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Mika.Core;

public sealed partial class TransferJob
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateDirectoryW(string path, nint security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int data, int length);

    string? CreateUniqueDirectory(string requested, CancellationToken token)
    {
        var candidate = requested;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (CreateDirectoryW(candidate, 0)) return candidate;
            int error = Marshal.GetLastWin32Error();
            if (error is not (80 or 183)) throw new Win32Exception(error);
            if (Spec.Conflict == Conflict.Ask) throw new TransferConflictException(requested);
            if (Spec.Conflict == Conflict.Skip) return null;
            candidate = Unique(requested, token, directory: true);
        }
    }

    bool TryMove(FileSystemInfo source, string requested, CancellationToken token, PlatformStore.TransferHistory? history)
    {
        const uint delete = 0x10000;
        using var handle = OpenItem(source.FullName, delete, FileShare.ReadWrite);
        VerifySource(handle);
        var path = requested;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (FileRename.Try(handle, path, out int error))
            {
                ResultPath = path;
                Count = Done = 1;
                LogPublication(history, "移动", source.FullName, path);
                return true;
            }
            if (error == 17) return false; // ERROR_NOT_SAME_DEVICE
            if (!Path.Exists(path)) throw new Win32Exception(error);
            if (Spec.Conflict == Conflict.Ask) throw new TransferConflictException(requested);
            if (Spec.Conflict == Conflict.Skip) { Skipped++; return true; }
            path = Unique(requested, token, source is DirectoryInfo);
        }
    }

    internal static SafeFileHandle PinDirectory(string path)
    {
        const uint delete = 0x10000, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        TreeScan.CheckDirectory(path);
        var handle = CreateFileW(path, delete, FileShare.ReadWrite, 0, FileMode.Open,
            backupSemantics | openReparsePoint, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    static void RemoveEmptySource(string path, string expected)
    {
        using var folder = PinDirectory(path);
        if (FolderUsage.Inspect(folder).Id != expected)
            throw new IOException("源目录已被替换，已停止清理");
        RequireNoDirectoryStreams(path);
        // FileDispositionInfo fails if another process added a child after enumeration.
        MarkForDeletion(folder);
    }

    internal static void MarkForDeletion(SafeFileHandle handle)
    {
        int dispose = 1;
        if (!SetFileInformationByHandle(handle, 4, ref dispose, sizeof(int)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static void RequireNoDirectoryStreams(string path)
    {
        var stream = FindFirstStreamW(path, 0, out _, 0);
        if (stream == -1)
        {
            if (Marshal.GetLastWin32Error() == 38) return; // ERROR_HANDLE_EOF
            throw new IOException("无法验证目录的备用数据流，已保留源目录");
        }
        FindClose(stream);
        throw new IOException("目录包含备用数据流，已保留源目录");
    }

    static void RequireMovable(FileInfo file)
    {
        if ((file.Attributes & (FileAttributes.Encrypted | FileAttributes.ReadOnly)) != 0)
            throw new IOException("无法安全跨卷移动只读或加密文件");
    }

    internal static string[] NamedStreams(string path) => NamedStreams(path, out _);

    internal static string[] NamedStreams(string path, out long bytes)
    {
        bytes = 0;
        var handle = FindFirstStreamW(path, 0, out var stream, 0);
        if (handle == -1) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            List<string>? names = null;
            do
            {
                if (stream.Name == "::$DATA") continue;
                if (!stream.Name.StartsWith(':') || !stream.Name.EndsWith(":$DATA", StringComparison.Ordinal) ||
                    stream.Name.AsSpan().IndexOfAny('/', '\\') >= 0)
                    throw new IOException("无法安全复制备用数据流");
                bytes = checked(bytes + stream.Length);
                (names ??= []).Add(stream.Name);
            }
            while (FindNextStreamW(handle, out stream));
            int error = Marshal.GetLastWin32Error();
            if (error != 38) throw new Win32Exception(error);
            if (names == null) return [];
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }
        finally { FindClose(handle); }
    }

    void VerifyNamedStreams(string source, string target, string[] expected, CancellationToken token,
        List<FileStream> held)
    {
        if (!expected.SequenceEqual(NamedStreams(target)))
            throw new IOException("目标文件的备用数据流不完整");
        foreach (string name in expected)
        {
            token.ThrowIfCancellationRequested();
            // Sharing is per stream. Pin all verified streams until the disposition is committed.
            var left = File.Open(source + name, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            held.Add(left);
            var right = File.Open(target + name, FileMode.Open, FileAccess.Read, FileShare.Read);
            held.Add(right);
            if (left.Length != right.Length || !EqualDigest(left, right, token))
                throw new IOException("备用数据流校验失败");
        }
    }

    void RemoveVerifiedSource(FileInfo file, FileStream input, string path, string[] streams, CancellationToken token)
    {
        // Pin the published copy, then lock the original name against replacement.
        TreeScan.CheckDirectory(Path.GetDirectoryName(path)!);
        if (TreeScan.Unsafe(new FileInfo(path))) throw new IOException("目标已变化，已保留源文件");
        using var output = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        const uint delete = 0x10000, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(file.FullName, delete, FileShare.Read, 0, FileMode.Open, openReparsePoint, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (FolderUsage.Inspect(output.SafeFileHandle).Id == FolderUsage.Inspect(input.SafeFileHandle).Id ||
            FolderUsage.Inspect(handle).Id != FolderUsage.Inspect(input.SafeFileHandle).Id ||
            !EqualDigest(input, output, token))
            throw new IOException("文件已变化或校验失败，已保留源文件");
        var held = new List<FileStream>();
        try
        {
            if (streams.Length != 0) VerifyNamedStreams(file.FullName, path, streams, token, held);
            if (!streams.SequenceEqual(NamedStreams(file.FullName)))
                throw new IOException("备用数据流已变化，已保留源文件");
            token.ThrowIfCancellationRequested();
            MarkForDeletion(handle);
        }
        finally { foreach (var stream in held) stream.Dispose(); }
    }
}
