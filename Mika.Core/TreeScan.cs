namespace Mika.Core;

public static class TreeScan
{
    public static bool Unsafe(FileSystemInfo info) => Unsafe(info.Attributes);

    internal static bool Unsafe(FileAttributes attributes) =>
        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline |
            (FileAttributes)0x440000)) != 0;

    public static void CheckDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (!dir.Exists || Unsafe(dir)) throw new IOException($"目录不可用或属于链接、云占位符：{dir}");
    }

    public static IEnumerable<FileSystemInfo> Walk(string root, CancellationToken token,
        Action<Exception> incomplete, Func<string, bool>? exclude = null)
    {
        CheckDirectory(root);
        Stack<DirectoryInfo> pending = new();
        pending.Push(new(root));
        while (pending.TryPop(out var dir))
        {
            PlatformJob.Checkpoint(token);
            FileSystemInfo[] children;
            try
            {
                if (Unsafe(dir)) throw new IOException($"已跳过链接：{dir}");
                children = dir.GetFileSystemInfos();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                incomplete(ex);
                continue;
            }
            foreach (var child in children)
            {
                PlatformJob.Checkpoint(token);
                if (exclude?.Invoke(child.FullName) == true) continue;
                if (Unsafe(child))
                {
                    incomplete(new IOException($"跳过链接或云占位符：{child.FullName}"));
                    continue;
                }
                if (child is DirectoryInfo folder) pending.Push(folder);
                yield return child;
            }
        }
    }
}
