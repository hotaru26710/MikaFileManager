using System.IO.Enumeration;

namespace Mika.Core;

internal readonly record struct FileRecord(string Path, string Name, bool Folder, long? Bytes, long Modified, long Created,
    FileAttributes Attributes);

internal static class CatalogScan
{
    public static IEnumerable<FileRecord> Walk(string root, CancellationToken token, Action<Exception> incomplete,
        Func<string, bool> exclude)
    {
        token.ThrowIfCancellationRequested();
        TreeScan.CheckDirectory(root);
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 65536
        };
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            PlatformJob.Checkpoint(token);
            try
            {
                var attributes = File.GetAttributes(dir);
                if ((attributes & FileAttributes.Directory) == 0 || TreeScan.Unsafe(attributes))
                {
                    incomplete(new IOException($"已跳过链接：{dir}"));
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                incomplete(ex);
                continue;
            }
            var prefix = dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
            var rows = new FileSystemEnumerable<FileRecord>(dir,
                (ref FileSystemEntry entry) =>
                {
                    var path = string.Concat(prefix.AsSpan(), entry.FileName);
                    var folder = entry.IsDirectory;
                    return new FileRecord(path, entry.FileName.ToString(), folder, folder ? null : entry.Length,
                        entry.LastWriteTimeUtc.LocalDateTime.Ticks, entry.CreationTimeUtc.LocalDateTime.Ticks,
                        entry.Attributes);
                }, options);
            IEnumerator<FileRecord>? enumerator;
            try { enumerator = rows.GetEnumerator(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                incomplete(ex);
                continue;
            }
            using (enumerator)
            {
                while (true)
                {
                    PlatformJob.Checkpoint(token);
                    FileRecord child;
                    try
                    {
                        if (!enumerator.MoveNext()) break;
                        child = enumerator.Current;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        incomplete(ex);
                        break;
                    }
                    if (exclude(child.Path)) continue;
                    if (TreeScan.Unsafe(child.Attributes))
                    {
                        incomplete(new IOException($"跳过链接或云占位符：{child.Path}"));
                        continue;
                    }
                    if (child.Folder) pending.Push(child.Path);
                    yield return child;
                }
            }
        }
    }

    public static FileRecord From(FileSystemInfo info)
    {
        var folder = info is DirectoryInfo;
        return new FileRecord(info.FullName, info.Name, folder, info is FileInfo file ? file.Length : null,
            info.LastWriteTime.Ticks, info.CreationTime.Ticks, info.Attributes);
    }
}
