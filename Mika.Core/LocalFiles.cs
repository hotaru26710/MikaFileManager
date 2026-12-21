using static Mika.Core.UiText;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO.Enumeration;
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

public readonly record struct SearchProgress(string Directory, long Scanned, int Found);

public static class LocalFiles
{
    static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    static readonly string[] Devices = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"];

    internal static bool ExactName(string path) => Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!,
        Path.GetFileName(path), new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseSensitive, AttributesToSkip = 0, IgnoreInaccessible = false
        }).Any();

    public static bool ValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Invalid) >= 0 || Reserved(name)) return false;
        // FileRename encodes UTF-16. Do not silently change an unmatched surrogate to U+FFFD.
        for (int i = 0; i < name.Length; i++)
            if (char.IsSurrogate(name[i]))
            {
                if (!char.IsSurrogatePair(name, i)) return false;
                i++;
            }
        return true;
    }

    static bool Reserved(ReadOnlySpan<char> name)
    {
        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd();
        foreach (var device in Devices)
            if (stem.Equals(device.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
        return stem.Length == 4 && "123456789¹²³".Contains(stem[3]) &&
            (stem[..3].Equals("COM".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
             stem[..3].Equals("LPT".AsSpan(), StringComparison.OrdinalIgnoreCase));
    }

    public static string Scope(string path, bool allowRoot = false)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new IOException(T("请选择本地磁盘上的具体文件夹。"));
        var dir = new DirectoryInfo(Path.GetFullPath(path));
        if ((!allowRoot && dir.Parent == null) || new DriveInfo(dir.Root.FullName).DriveType != DriveType.Fixed)
            throw new IOException(T("请选择本地固定磁盘上的有效目录。"));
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
                throw new IOException(T("范围内不能包含链接或挂载点。"));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateDirectoryW(string path, nint security);

    public static void CreateFolder(string directory, string name)
    {
        CreateDirectoryExclusive(directory, name);
        PlatformStore.Current?.Log("创建目录", directory, Path.Combine(directory, name), "本地", "成功");
    }

    internal static void CreateDirectoryExclusive(string directory, string name)
    {
        var parent = Scope(directory, allowRoot: true);
        if (!ValidName(name))
            throw new IOException(T("请输入单个有效文件夹名。"));
        if (!CreateDirectoryW(Path.Combine(parent, name), 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static SearchPage Search(string directory, Func<Entry, bool> matches, CancellationToken token, bool includeFolders = false,
        string? nameContains = null, Action<SearchProgress>? progress = null, Action<Entry>? found = null)
    {
        const int limit = 200;
        token.ThrowIfCancellationRequested();
        var root = Scope(directory, allowRoot: true);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        var results = new List<Entry>();
        int skipped = 0;
        long scanned = 0, nextReport = 0;
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 16384 };
        string current = root;
        void Report()
        {
            if (progress == null || Environment.TickCount64 < nextReport) return;
            nextReport = Environment.TickCount64 + 150;
            progress(new(current, scanned, results.Count));
        }

        bool Include(ref FileSystemEntry item)
        {
            token.ThrowIfCancellationRequested();
            if ((++scanned & 255) == 0) Report();
            if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
            {
                skipped++;
                return false;
            }
            if (item.IsDirectory)
            {
                pending.Push(new DirectoryInfo(item.ToFullPath()));
                if (!includeFolders) return false;
            }
            return nameContains == null || item.FileName.Contains(nameContains, StringComparison.OrdinalIgnoreCase);
        }

        while (pending.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                current = dir.FullName;
                Report();
                // Recheck ancestors in case a queued directory was replaced by a link.
                EnsurePlainDirectory(dir);
                var entries = new FileSystemEnumerable<Entry>(current,
                    static (ref FileSystemEntry item) => new(item.ToFullPath(), item.IsDirectory, "",
                        item.LastWriteTimeUtc.LocalDateTime, item.IsDirectory ? null : item.Length), options)
                {
                    ShouldIncludePredicate = Include
                };
                foreach (var entry in entries)
                {
                    if (!matches(entry)) continue;
                    if (results.Count == limit)
                    {
                        progress?.Invoke(new(current, scanned, results.Count));
                        return new(results, true, skipped);
                    }
                    results.Add(entry);
                    found?.Invoke(entry);
                }
            }
            catch (Exception ex) when (dir.FullName != root && ex is IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        progress?.Invoke(new(current, scanned, results.Count));
        return new(results, false, skipped);
    }
}
