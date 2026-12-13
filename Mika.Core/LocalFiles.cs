using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Mika.Core;

public sealed class Workspace
{
    public ObservableCollection<Entry> Items { get; } = [];

    public void Pin(IEnumerable<Entry> entries)
    {
        foreach (var item in entries)
            if (!Items.Any(e => StringComparer.OrdinalIgnoreCase.Equals(e.Path, item.Path)))
                Items.Add(item);
    }

    public void Unpin(Entry item) => Items.Remove(item);
}

public sealed record SearchPage(IReadOnlyList<Entry> Items, bool Truncated, int Skipped);

public static class LocalFiles
{
    public static string Scope(string path, bool allowRoot = false)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new IOException("请选择本地磁盘上的具体文件夹。");
        var dir = new DirectoryInfo(Path.GetFullPath(path));
        if ((!allowRoot && dir.Parent == null) || new DriveInfo(dir.Root.FullName).DriveType != DriveType.Fixed)
            throw new IOException("请选择本地固定磁盘上的有效目录。");
        EnsurePlainDirectory(dir);
        return dir.FullName;
    }

    static void EnsurePlainDirectory(DirectoryInfo dir)
    {
        var chain = new Stack<DirectoryInfo>();
        for (var part = dir; part != null; part = part.Parent) chain.Push(part);
        while (chain.TryPop(out var component))
        {
            var flags = File.GetAttributes(component.FullName);
            if (!flags.HasFlag(FileAttributes.Directory) || flags.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("范围内不能包含链接或挂载点。");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateDirectoryW(string path, nint security);

    public static void CreateFolder(string directory, string name)
    {
        var parent = Scope(directory);
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("请输入单个有效文件夹名。");
        if (!CreateDirectoryW(Path.Combine(parent, name), 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        PlatformStore.Current?.Log("创建目录", parent, Path.Combine(parent, name), "本地", "成功");
    }

    public static SearchPage Search(string directory, Func<Entry, bool> matches, CancellationToken token)
    {
        const int limit = 200;
        var root = Scope(directory, allowRoot: true);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        var results = new List<Entry>();
        int skipped = 0;
        while (pending.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                EnsurePlainDirectory(dir);
                foreach (var item in dir.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
                    {
                        skipped++;
                        continue;
                    }
                    if (item is DirectoryInfo child) pending.Push(child);
                    else if (item is FileInfo file)
                    {
                        var entry = new Entry(file.FullName, false, "", file.LastWriteTime, file.Length);
                        if (!matches(entry)) continue;
                        if (results.Count == limit) return new(results, true, skipped);
                        results.Add(entry);
                    }
                }
            }
            catch (Exception ex) when (dir.FullName != root && ex is IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        return new(results, false, skipped);
    }
}
