using static Mika.Core.UiText;
namespace Mika.Core;

public sealed record RenameStep(Entry Source, string Target)
{
    public string Preview => $"{Source.Name}  →  {Path.GetFileName(Target)}";
    public bool Changed => Source.Path != Target;
}

public static class BatchRename
{
    static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"
    };

    static bool Reserved(string name)
    {
        var stem = name.Split('.', 2)[0].TrimEnd();
        return Devices.Contains(stem) || stem.Length == 4 && "123456789¹²³".Contains(stem[3]) &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
    }

    public static RenameStep[] Plan(Entry[] entries, string pattern, string find, string replacement,
        CancellationToken token = default)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = new RenameStep[entries.Length];
        var parent = Path.GetDirectoryName(entries[0].Path);
        for (int i = 0; i < entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (parent == null || !Path.IsPathFullyQualified(entry.Path) || Path.GetDirectoryName(entry.Path) != parent)
                throw new IOException(T("请选择同一目录中的文件或文件夹。"));
            var original = entry.Name;
            var ext = entry.Folder || original.LastIndexOf('.') <= 0 ? "" : Path.GetExtension(original);
            var stem = original[..^ext.Length];
            if (find.Length > 0) stem = stem.Replace(find, replacement, StringComparison.Ordinal);
            var title = pattern.Replace("{n}", (i + 1).ToString("D3")).Replace("{name}", stem);
            var name = title + ext;
            if (string.IsNullOrWhiteSpace(title) || name.Length > 255 || name.IndexOfAny(Invalid) >= 0 ||
                name.EndsWith('.') || name.EndsWith(' ') || Reserved(name))
                throw new IOException(F("名称无效或为系统保留名：{0}", name));
            if (!names.Add(name)) throw new IOException(F("名称重复：{0}，请添加序号 {{n}}。", name));
            var target = Path.Combine(parent, name);
            if (target != entry.Path && Path.Exists(target))
                throw new IOException(F("目标已存在：{0}。请更换名称。", name));
            steps[i] = new(entry, target);
        }
        return steps;
    }

    public static void Apply(RenameStep[] steps)
    {
        int completed = 0;
        foreach (var step in steps)
        {
            if (!step.Changed) continue;
            try
            {
                if (step.Source.Folder) Directory.Move(step.Source.Path, step.Target);
                else File.Move(step.Source.Path, step.Target, overwrite: false);
                completed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(F("已更名 {0} 项，在 {1} 处停止。{2}", completed, step.Source.Name, ex.Message), ex);
            }
        }
    }
}
