using static Mika.Core.UiText;
using System.IO.Compression;

namespace Mika.Core;

public static class ExplorerFiles
{
    static string Destination(string folder, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException(T("请输入有效名称，不能包含路径。"));
        return Path.Combine(folder, name);
    }

    public static string CreateText(string folder, string name)
    {
        var path = Destination(folder, name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? name : name + ".txt");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        return path;
    }

    public static async Task<string> CompressAsync(string folder, string name, Entry[] selection, CancellationToken token = default)
    {
        var path = Destination(folder, name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? name : name + ".zip");
        if (Path.Exists(path)) throw new IOException(T("同名项目已存在，请换一个名称。"));
        if (selection.Length == 0 || selection.Any(e => !folder.Equals(e.Location, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(T("请选择当前目录中的项目。"));
        var temp = Path.Combine(folder, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var item in selection) await AddAsync(zip, item.Path, item.Name, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path);
            return path;
        }
        catch { File.Delete(temp); throw; }
    }

    static async Task AddAsync(ZipArchive zip, string path, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var flags = File.GetAttributes(path);
        if (flags.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(F("无法压缩链接或挂载点：{0}", path));
        if (!flags.HasFlag(FileAttributes.Directory))
        {
            await zip.CreateEntryFromFileAsync(path, name, token).ConfigureAwait(false);
            return;
        }
        zip.CreateEntry(name + "/");
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
            await AddAsync(zip, child, name + "/" + Path.GetFileName(child), token).ConfigureAwait(false);
    }

    public static async Task<string> ExtractAsync(string archive, string name, CancellationToken token = default)
    {
        var folder = Path.GetDirectoryName(archive)!;
        var path = Destination(folder, name);
        if (Path.Exists(path)) throw new IOException(T("同名项目已存在，请换一个名称。"));
        var temp = Path.GetRandomFileName();
        LocalFiles.CreateDirectoryExclusive(folder, temp);
        var staging = Path.Combine(folder, temp);
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            long remaining = new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.FullName.Contains(':') || entry.FullName.Split('/', '\\').Contains(".."))
                    throw new IOException(T("压缩包包含不安全的路径。"));
                if (entry.Length > remaining) throw new IOException(T("磁盘空间不足。"));
                remaining -= entry.Length;
            }
            await zip.ExtractToDirectoryAsync(staging, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, path);
        }
        catch
        {
            Directory.Delete(staging, true);
            throw;
        }
        return path;
    }
}
