using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mika.Core;

public interface ILocalQueryModel
{
    string Label => "本机 AI";
    Task<string?> InterpretAsync(string question, CancellationToken token);
}

public sealed class FileQuery
{
    private sealed record Conditions(string? Kind = null, string? Name = null, int? Days = null, int? OverMB = null);
    static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 2
    };

    static readonly Dictionary<string, string[]> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PDF"] = [".pdf"], ["图片"] = [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"],
        ["Word"] = [".doc", ".docx"], ["Excel"] = [".xls", ".xlsx"], ["文本"] = [".txt", ".md"]
    };
    readonly Conditions filters;
    readonly DateTime? since;
    public string? NameFilter => filters.Name;
    public string Preview { get; }

    FileQuery(Conditions value, string mode)
    {
        filters = value;
        since = value.Days is int days ? DateTime.Now.AddDays(-days) : null;
        var parts = new List<string> { mode };
        if (value.Kind != null) parts.Add(string.Join(" / ", Types[value.Kind]));
        if (value.Name != null) parts.Add($"文件名包含「{value.Name}」");
        if (since != null) parts.Add($"修改时间 ≥ {since:yyyy-MM-dd HH:mm:ss}");
        if (value.OverMB != null) parts.Add($"大小 > {value.OverMB} MiB");
        Preview = string.Join(" · ", parts);
    }

    public bool Matches(Entry item) => !item.Folder &&
        (filters.Kind == null || Types[filters.Kind].Contains(Path.GetExtension(item.Name), StringComparer.OrdinalIgnoreCase)) &&
        (filters.Name == null || item.Name.Contains(filters.Name, StringComparison.OrdinalIgnoreCase)) &&
        (since == null || item.Modified >= since) &&
        (filters.OverMB == null || item.Bytes > filters.OverMB * 1048576L);

    static bool Valid(Conditions c) => c != new Conditions() &&
        (c.Kind == null || Types.ContainsKey(c.Kind)) &&
        (c.Name == null || (c.Name.Length <= 80 && !string.IsNullOrWhiteSpace(c.Name) &&
            !c.Name.Contains("..") && !Regex.IsMatch(c.Name, """[\\/:*?"<>|\p{C}]"""))) &&
        c.Days is null or (> 0 and <= 3650) && c.OverMB is null or (> 0 and <= 1000000);

    public static async Task<FileQuery> PlanAsync(string question, ILocalQueryModel? model, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(question) || question.Length > 200 || question.Contains("..") ||
            Regex.IsMatch(question, @"[\\/:\p{C}]|删除|移动|复制|执行|重命名|打开|全盘"))
            throw new ArgumentException("仅支持当前文件夹的只读查询，请勿输入路径或操作命令。");

        if (model != null)
        {
            var json = await model.InterpretAsync(question, token);
            token.ThrowIfCancellationRequested();
            if (json is { Length: > 0 and <= 512 })
            {
                try
                {
                    if (JsonSerializer.Deserialize<Conditions>(json, Strict) is { } c && Valid(c))
                        return new FileQuery(c, model.Label);
                }
                catch (JsonException) { /* 非结构化输出只允许回退到完整匹配的规则。 */ }
            }
        }

        var match = Regex.Match(question.Trim(),
            @"^(?:帮我)?(?:找出|查找|搜索|找)?\s*" +
            @"(?:(?:最近|近)\s*([1-9][0-9]{0,3})\s*天(?:内)?(?:修改)?的?\s*)?" +
            @"(?:大于\s*([1-9][0-9]{0,6})\s*Mi?B的?\s*)?" +
            @"(?:文件名包含\s*“([^”]+)”的?\s*)?" +
            @"(PDF|图片|Word|Excel|文本)?\s*(?:文件)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        string? Part(int i) => match.Groups[i].Success ? match.Groups[i].Value : null;
        int? Number(int i) => int.TryParse(Part(i), out int n) ? n : null;
        var rules = new Conditions(Part(4), Part(3), Number(1), Number(2));
        if (!match.Success || !Valid(rules))
            throw new ArgumentException("规则模式（非 AI）无法完整识别。试试「最近7天修改的 PDF 文件」或「大于10MB的图片」。");
        return new FileQuery(rules, "模型不可用或输出无效 · 规则模式（非 AI）");
    }
}
