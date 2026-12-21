using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static Mika.Core.UiText;

namespace Mika.Core;

public sealed partial class BatchRename
{
    readonly Entry[] entries;
    readonly string parent, parentId;
    readonly Guid[] fileIds;
    readonly HashSet<string>? existing;

    public static BatchRename Capture(Entry[] entries, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try { return new(entries, token); }
        catch (Win32Exception ex) { throw new IOException(ex.Message, ex); }
    }

    BatchRename(Entry[] selection, CancellationToken token)
    {
        if (selection.Length == 0 || Path.GetDirectoryName(selection[0].Path) is not { Length: > 0 } folder)
            throw new IOException(T("请选择同一目录中的文件或文件夹。"));
        parent = folder;
        entries = (Entry[])selection.Clone();
        fileIds = new Guid[entries.Length];
        var selected = new Dictionary<string, int>(entries.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = entries[i];
            if (item.OriginalPath != null || !Path.IsPathFullyQualified(item.Path) ||
                !Path.GetDirectoryName(item.Path.AsSpan()).SequenceEqual(parent.AsSpan()) ||
                !selected.TryAdd(item.Name, i))
                throw new IOException(T("请选择同一目录中的文件或文件夹。"));
        }

        TreeScan.CheckDirectory(parent);
        using var directory = TransferJob.OpenItem(parent, 0, FileShare.ReadWrite);
        parentId = FolderUsage.TryIdentity(directory) ?? throw new IOException(T("所在文件夹已被替换。"));
        // Avoid enumerating an entire folder to rename just a handful of items.
        if (entries.Length >= 128) existing = ReadDirectory(selected, token);
        for (int i = 0; i < entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (fileIds[i] != Guid.Empty) continue;
            using var item = TransferJob.OpenItem(entries[i].Path);
            _ = FolderUsage.Inspect(item, out fileIds[i]);
            CheckItem(entries[i], TransferJob.ReadBasic(item).Attributes, fileIds[i]);
        }
    }

    static void CheckItem(Entry entry, FileAttributes attributes, Guid id)
    {
        if (id == Guid.Empty || TreeScan.Unsafe(attributes) ||
            attributes.HasFlag(FileAttributes.Directory) != entry.Folder)
            throw new IOException(F("原项目已被替换或链接：{0}", entry.Path));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle directory, int kind, [Out] byte[] buffer, int length);

    // FILE_ID_EXTD_DIR_INFO gives the name and 128-bit ID in a single directory pass.
    // On providers without that information, query each selected handle instead.
    HashSet<string>? ReadDirectory(Dictionary<string, int> selected, CancellationToken token)
    {
        const int fileIdExtdDirectoryInfo = 19, header = 88;
        using var handle = TransferJob.OpenItem(parent, 1, FileShare.ReadWrite);
        if (FolderUsage.TryIdentity(handle) != parentId) throw new IOException(T("所在文件夹已被替换。"));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!GetFileInformationByHandleEx(handle, fileIdExtdDirectoryInfo, buffer, buffer.Length))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 18) return names; // ERROR_NO_MORE_FILES
                    if (error is 1 or 50 or 87 or 124) return null;
                    throw new Win32Exception(error);
                }
                ReadOnlySpan<byte> row = buffer;
                while (row.Length >= header)
                {
                    int next = BinaryPrimitives.ReadInt32LittleEndian(row);
                    int length = BinaryPrimitives.ReadInt32LittleEndian(row[60..]);
                    if (length <= 0 || (length & 1) != 0 || length > row.Length - header ||
                        next != 0 && (next < header + length || next > row.Length - header))
                        throw new IOException(T("所在文件夹已被替换。"));
                    var name = MemoryMarshal.Cast<byte, char>(row.Slice(header, length)).ToString();
                    bool first = names.Add(name);
                    if (selected.TryGetValue(name, out int index))
                    {
                        var entry = entries[index];
                        if (!first || name != entry.Name) throw new IOException(F("原项目已被替换或链接：{0}", entry.Path));
                        var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(row[56..]);
                        fileIds[index] = new Guid(row.Slice(72, 16));
                        if (fileIds[index] != Guid.Empty) CheckItem(entry, attributes, fileIds[index]);
                    }
                    if (next == 0) break;
                    row = row[next..];
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
