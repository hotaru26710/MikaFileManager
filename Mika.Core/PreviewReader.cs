using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Mika.Core;

public static class PreviewReader
{
    public static readonly HashSet<string> Code = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".py", ".js", ".ts", ".java", ".c", ".cpp", ".h", ".hpp", ".html", ".css", ".json",
        ".xml", ".yaml", ".yml", ".toml", ".ini", ".jsx", ".tsx", ".sql", ".rs", ".go",
        ".htm", ".scss", ".vue", ".php", ".rb", ".lua", ".swift", ".kt", ".dart", ".r", ".ps1",
        ".bat", ".cmd", ".sh", ".jsonc", ".xaml", ".csproj", ".props", ".config", ".conf", ".cfg",
        ".gradle", ".mjs", ".cjs", ".fs", ".vb", ".tex", ".sln", ".slnx"
    };

    public static void Validate(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            new DriveInfo(path).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("仅预览本地文件");
        TreeScan.CheckDirectory(Path.GetDirectoryName(path)!);
        if (TreeScan.Unsafe(new FileInfo(path))) throw new IOException("不自动加载链接、离线或云文件");
    }

    public static string Read(string path, CancellationToken token, string? originalName = null)
    {
        Validate(path);
        token.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        var ext = Path.GetExtension(originalName ?? path).ToLowerInvariant();
        if (ext is ".7z" or ".rar")
            return ArchiveListing.ListAsync(path, token).GetAwaiter().GetResult();
        bool listing = ext is ".zip" or ".jar" or ".apk" or ".nupkg" or ".epub";
        bool openDocument = ext is ".odt" or ".ods" or ".odp";
        if (listing || openDocument || ext is ".docx" or ".pptx" or ".xlsx" or ".docm" or ".xlsm" or ".pptm" or ".ppsx" or ".dotx")
        {
            if (stream.Length > 64 * 1024 * 1024) throw new IOException("压缩容器超过 64 MiB 预览限制");
            using var zip = new ZipArchive(stream);
            var text = new StringBuilder();
            if (zip.Entries.Count > 5000) throw new InvalidDataException("目录项超过 5000");
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (text.Length > 128 * 1024) { text.AppendLine("…已截断"); break; }
                if (listing)
                {
                    text.AppendLine($"{entry.FullName}   {entry.Length:N0} B · 压缩后 {entry.CompressedLength:N0} B");
                    continue;
                }
                if (openDocument ? entry.FullName != "content.xml" : entry.FullName != "word/document.xml" && entry.FullName != "xl/sharedStrings.xml" &&
                    !entry.FullName.StartsWith("ppt/slides/slide", StringComparison.Ordinal) &&
                    !entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal)) continue;
                if (entry.Length > 2_000_000 || entry.Length > 200 * entry.CompressedLength)
                    throw new InvalidDataException("文档解压量或压缩比超限");
                using var part = entry.Open();
                using var reader = XmlReader.Create(part, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2_000_000
                });
                int start = text.Length;
                while (reader.Read() && text.Length < 128 * 1024)
                {
                    token.ThrowIfCancellationRequested();
                    if (reader.NodeType == XmlNodeType.Text)
                        text.AppendLine(reader.Value[..Math.Min(reader.Value.Length, 131072 - text.Length)]);
                }
                if (text.Length > start) text.AppendLine();
                if (text.Length >= 131072)
                {
                    text.AppendLine("…已截断");
                    break;
                }
            }
            if (!listing && text.Length == 0) throw new InvalidDataException("没有预览");
            return listing ? $"{zip.Entries.Count} 项\n{text}" : "Office 文本摘录（不保留排版）\n" + text;
        }
        if (ext == ".tar")
        {
            using var tar = new TarReader(stream);
            var text = new StringBuilder();
            int count = 0;
            while (tar.GetNextEntry() is { } item)
            {
                token.ThrowIfCancellationRequested();
                if (++count > 5000 || text.Length > 128 * 1024) throw new InvalidDataException("目录项过多");
                text.AppendLine($"{item.Name}   {item.Length:N0} B");
            }
            return $"{count} 项\n{text}";
        }
        if (!Code.Contains(ext) && ext is not (".txt" or ".md" or ".log" or ".csv" or ".markdown" or ".tsv"
            or ".srt" or ".vtt" or ".lrc" or ".ass" or ".diff" or ".patch" or ".properties" or ".gitignore")
            && Path.GetFileName(originalName ?? path).ToUpperInvariant() is not ("README" or "LICENSE" or "DOCKERFILE" or "MAKEFILE"))
            throw new NotSupportedException("暂不支持此格式的预览");
        var data = new byte[Math.Min(stream.Length, 131072)];
        stream.ReadExactly(data);
        string result;
        try
        {
            using var reader = new StreamReader(new MemoryStream(data), new UTF8Encoding(false, true), true);
            result = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            result = Encoding.GetEncoding(54936).GetString(data);
        }
        if (stream.Length > data.Length) return result + "\n…仅显示前 128 KiB";
        if (ext == ".json")
        {
            using var doc = JsonDocument.Parse(result);
            result = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
        }
        return result;
    }
}
