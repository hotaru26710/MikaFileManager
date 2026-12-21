using static Mika.Core.UiText;
using System.Globalization;
using System.ComponentModel;
using System.Runtime.Versioning;

namespace Mika.Core;

public sealed record RenameStep(Entry Source, string Target)
{
    internal Guid FileId { get; init; }
    internal string? ParentId { get; init; }
    public string Preview { get; } = $"{Source.Name}  →  {Path.GetFileName(Target)}";
    public bool Changed => Source.Path != Target;
}

public sealed record RenameResult(int Completed, PathEdit? History, IOException? Error, bool Canceled);

public sealed partial class BatchRename
{
    readonly record struct PatternPart(bool Number, bool Name, string Literal);

    static PatternPart[] ParsePattern(string pattern)
    {
        List<PatternPart> parts = [];
        int position = 0;
        while (position < pattern.Length)
        {
            int number = pattern.IndexOf("{n}", position, StringComparison.Ordinal);
            int name = pattern.IndexOf("{name}", position, StringComparison.Ordinal);
            if (number < 0 && name < 0)
            {
                parts.Add(new(false, false, pattern[position..]));
                break;
            }
            bool isName;
            int next;
            if (number < 0) { next = name; isName = true; }
            else if (name < 0) { next = number; isName = false; }
            else if (name < number) { next = name; isName = true; }
            else { next = number; isName = false; }
            if (next > position) parts.Add(new(false, false, pattern[position..next]));
            parts.Add(isName ? new(false, true, "") : new(true, false, ""));
            position = next + (isName ? 6 : 3);
        }
        return parts.ToArray();
    }

    static bool IsWhiteSpace(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
            if (!char.IsWhiteSpace(c)) return false;
        return true;
    }

    static string BuildName(PatternPart[] parts, string stem, int index, int extLength,
        string sourceName, out int titleLength)
    {
        Span<char> digits = stackalloc char[32];
        (index + 1).TryFormat(digits, out int digitLength, "D3", CultureInfo.CurrentCulture);
        int length = extLength;
        foreach (var part in parts)
        {
            length += part.Number ? digitLength : part.Name ? stem.Length : part.Literal.Length;
            if (length > 255) throw new IOException(T("名称不能超过 255 个字符。"));
        }
        titleLength = length - extLength;
        return string.Create(length, (parts, stem, index, sourceName, extLength),
            static (target, state) =>
            {
                Span<char> number = stackalloc char[32];
                (state.index + 1).TryFormat(number, out int nlen, "D3", CultureInfo.CurrentCulture);
                number = number[..nlen];
                int offset = 0;
                foreach (var part in state.parts)
                {
                    ReadOnlySpan<char> piece = part.Number ? number :
                        part.Name ? state.stem.AsSpan() : part.Literal.AsSpan();
                    piece.CopyTo(target[offset..]);
                    offset += piece.Length;
                }
                if (state.extLength > 0)
                    state.sourceName.AsSpan(state.sourceName.Length - state.extLength, state.extLength).CopyTo(target[offset..]);
            });
    }

    public static RenameStep[] Plan(Entry[] entries, string pattern, string find, string replacement,
        CancellationToken token = default) => Capture(entries, token).Preview(pattern, find, replacement, token);

    public RenameStep[] Preview(string pattern, string find, string replacement, CancellationToken token = default)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = new RenameStep[entries.Length];
        var parts = ParsePattern(pattern);
        for (int i = 0; i < entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            var sourceName = entry.Path;
            var original = Path.GetFileName(sourceName.AsSpan());
            var ext = entry.Folder || original.LastIndexOf('.') <= 0 ? default : Path.GetExtension(original);
            var stem = original[..^ext.Length];
            string stemText = find.Length > 0
                ? stem.ToString().Replace(find, replacement, StringComparison.Ordinal)
                : stem.ToString();
            var name = BuildName(parts, stemText, i, ext.Length, sourceName, out int titleLength);

            var title = name.AsSpan(0, titleLength);
            if (IsWhiteSpace(title) || !LocalFiles.ValidName(name))
                throw new IOException(F("名称无效或为系统保留名：{0}", name));
            if (!names.Add(name)) throw new IOException(F("名称重复：{0}，请添加序号 {{n}}。", name));
            var target = Path.Combine(parent, name);
            if (!target.Equals(entry.Path, StringComparison.OrdinalIgnoreCase) &&
                (existing?.Contains(name) ?? Path.Exists(target)))
                throw new IOException(F("目标已存在：{0}。请更换名称。", name));
            steps[i] = new(entry, target) { FileId = fileIds[i], ParentId = parentId };
        }
        return steps;
    }

    // Inline F2 accepts a literal leaf including its extension, never template syntax.
    internal RenameStep Single(string name)
    {
        if (entries.Length != 1 || !LocalFiles.ValidName(name))
            throw new IOException(T("请输入有效的名称，不可包含路径或以空格、句点结尾。"));
        return new(entries[0], Path.Combine(parent, name)) { FileId = fileIds[0], ParentId = parentId };
    }

    public static void Apply(RenameStep[] steps)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (ApplyTracked(steps).Error is { } error) throw error;
    }

    [SupportedOSPlatform("windows")]
    public static RenameResult ApplyTracked(RenameStep[] steps, IProgress<int>? progress = null,
        CancellationToken token = default)
    {
        int completed = 0;
        long nextUpdate = 0;
        var current = steps.FirstOrDefault(step => step.Changed);
        if (current == null) return new(0, null, null, false);
        var parent = Path.GetDirectoryName(current.Source.Path)!;
        string? parentId = current.ParentId;
        List<(string Before, string After, string Id)>? applied = [];
        RenameResult Finish(IOException? error = null, bool canceled = false) => new(completed,
            applied is { Count: > 0 } ? PathEdit.Renamed(applied, parentId!) : null, error, canceled);
        try
        {
            token.ThrowIfCancellationRequested();
            TreeScan.CheckDirectory(parent);
            using var directory = TransferJob.OpenItem(parent, 0, FileShare.ReadWrite);
            if (parentId == null || FolderUsage.TryIdentity(directory) != parentId ||
                TreeScan.Unsafe(TransferJob.ReadBasic(directory).Attributes))
                throw new IOException(T("所在文件夹已被替换。"));
            foreach (var step in steps)
            {
                if (!step.Changed) continue;
                current = step;
                token.ThrowIfCancellationRequested();
                if (step.ParentId != parentId || Path.GetDirectoryName(step.Target) != parent ||
                    Path.GetDirectoryName(step.Source.Path) != parent || !LocalFiles.ValidName(Path.GetFileName(step.Target)))
                    throw new IOException(T("请选择同一目录中的文件或文件夹。"));

                // Never re-open a source by name after checking its ID.
                const uint deleteAndReadAttributes = 0x10080;
                using var handle = TransferJob.OpenItem(step.Source.Path, deleteAndReadAttributes, FileShare.ReadWrite);
                var info = FolderUsage.Inspect(handle, out var id);
                CheckItem(step.Source, TransferJob.ReadBasic(handle).Attributes, id);
                if (step.FileId != id) throw new IOException(F("原项目已被替换或链接：{0}", step.Source.Path));
                token.ThrowIfCancellationRequested();
                if (!FileRename.Try(handle, step.Target, out int error)) throw new Win32Exception(error);
                completed++;
                if (info.Links > 1 || completed > 4096) applied = null;
                applied?.Add((step.Source.Path, step.Target, info.Id));
                if (progress != null && Environment.TickCount64 >= nextUpdate)
                {
                    progress.Report(completed);
                    nextUpdate = Environment.TickCount64 + 100;
                }
            }
            return Finish();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Finish(canceled: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return Finish(new IOException(F("已更名 {0} 项，在 {1} 处停止。{2}", completed, current.Source.Name, ex.Message), ex));
        }
    }
}
