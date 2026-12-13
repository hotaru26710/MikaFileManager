using System.Text.RegularExpressions;
using TinyPinyin;

namespace Mika.Core;

public sealed class NameQuery
{
    readonly List<Func<Entry, DateTime, bool>> tests = [];
    const StringComparison Ignore = StringComparison.OrdinalIgnoreCase;
    public string Literal { get; } = "";
    public bool Matches(Entry entry, DateTime created) => tests.All(test => test(entry, created));

    public NameQuery(string text)
    {
        if (text.Length > 1024 || string.IsNullOrWhiteSpace(text)) throw new FormatException("请输入 1–1024 个字符");
        foreach (Match part in Regex.Matches(text, """(?:[^\s"]+|"[^"]*")+""", RegexOptions.NonBacktracking))
        {
            var pair = part.Value.Replace("\"", "").Split(':', 2);
            var key = pair.Length == 1 ? "name" : pair[0].ToLowerInvariant();
            var value = pair[^1];
            if (value.Length == 0) throw new FormatException("缺少条件值");
            switch (key)
            {
                case "ext": tests.Add((e, _) => !e.Folder && Path.GetExtension(e.Name).Equals("." + value.TrimStart('.'), Ignore)); break;
                case "type":
                    if (value is not ("folder" or "file")) throw new FormatException("type 仅接受 folder 或 file");
                    tests.Add((e, _) => e.Folder == (value == "folder")); break;
                case "path": tests.Add((e, _) => e.Path.StartsWith(value, Ignore)); break;
                case "created": case "modified":
                    var date = value == "today" ? DateTime.Today : DateTime.Parse(value).Date;
                    tests.Add((e, created) => (key == "created" ? created : e.Modified)?.Date == date); break;
                case "size":
                    var m = Regex.Match(value, @"^([<>]=?|=)?(\d+(?:\.\d+)?)([KMGT]?)B?$", RegexOptions.IgnoreCase);
                    if (!m.Success) throw new FormatException("大小示例 size:>1GB");
                    var bytes = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) *
                        Math.Pow(1024, "KMGT".IndexOf(m.Groups[3].Value.ToUpperInvariant().FirstOrDefault()) + 1);
                    tests.Add((e, _) => m.Groups[1].Value switch
                    {
                        ">" => e.Bytes > bytes, "<" => e.Bytes < bytes, ">=" => e.Bytes >= bytes,
                        "<=" => e.Bytes <= bytes, _ => e.Bytes == bytes
                    });
                    break;
                case "py": tests.Add((e, _) => PinyinHelper.GetPinyin(e.Name, "").Contains(value, Ignore) ||
                    PinyinHelper.GetPinyinInitials(e.Name).Contains(value, Ignore)); break;
                case "fuzzy":
                    tests.Add((e, _) =>
                    {
                        int i = 0;
                        foreach (var c in e.Name)
                            if (char.ToUpperInvariant(c) == char.ToUpperInvariant(value[i]) && ++i == value.Length) return true;
                        return false;
                    });
                    break;
                case "name" when !value.Contains('*') && !value.Contains('?'):
                    if (value.Length > Literal.Length) Literal = value;
                    tests.Add((e, _) => e.Name.Contains(value, Ignore)); break;
                case "name": case "regex":
                    var regex = new Regex(key == "regex" ? value : "^" + Regex.Escape(value)
                        .Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
                    tests.Add((e, _) => regex.IsMatch(e.Name)); break;
                default: throw new FormatException($"未知条件 {key}");
            }
        }
        if (tests.Count == 0) throw new FormatException("无有效条件");
    }
}
