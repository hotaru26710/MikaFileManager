using System.Globalization;

namespace Mika.Core;

public static class UiText
{
    static readonly Dictionary<string, string> strings = new(StringComparer.Ordinal);

    internal static string Resolve(IEnumerable<string> preferences)
    {
        foreach (var tag in preferences)
        {
            var parts = tag.ToLowerInvariant().Split('-');
            switch (parts[0])
            {
                case "en": case "es": case "ja": return parts[0];
                case "zh":
                    if (parts.Contains("hans")) return "zh-CN";
                    if (parts.Contains("hk") || parts.Contains("mo")) return "zh-HK";
                    if (parts.Contains("tw") || parts.Contains("hant")) return "zh-TW";
                    return "zh-CN";
            }
        }
        return "en";
    }

    // Called once before WinUI creates controls or starts background workers.
    public static void Initialize(IEnumerable<string> preferences)
    {
        var language = Resolve(preferences);
        CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo(language);
        strings.Clear();
        if (language == "zh-CN") return;
        foreach (var pair in Load(language)) strings.Add(pair.Key, pair.Value);
    }

    internal static Dictionary<string, string> Load(string language)
    {
        using var reader = new StreamReader(typeof(UiText).Assembly.GetManifestResourceStream("Mika.Core.Strings.tsv")!);
        var column = Array.IndexOf(reader.ReadLine()!.Split('\t'), language);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var cells = line.Split('\t');
            result.Add(cells[0], cells[column]);
        }
        return result;
    }

    public static string T(string key) => strings.GetValueOrDefault(key, key);
    public static string F(string key, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(key), args);
}
