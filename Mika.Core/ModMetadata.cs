using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Mika.Core;

internal static class ModMetadata
{
    static readonly Regex Field = new("""^\s*(\w+)\s*=\s*["']?([^"'\r\n#]+)""", RegexOptions.NonBacktracking);
    public static bool ReadForge(ZipArchive archive, string path, Dictionary<string,string> mods,
        List<(string source,string id,string version,bool optional)> deps)
    {
        var entry = archive.GetEntry("META-INF/neoforge.mods.toml") ?? archive.GetEntry("META-INF/mods.toml");
        if (entry == null || entry.Length > 262144) return false;
        using var reader = new StreamReader(entry.Open());
        var buffer = new char[262145];
        int count = reader.ReadBlock(buffer);
        if (count == buffer.Length) return false;
        string section = "";
        Dictionary<string,string> values = [];
        bool found = false;
        void Flush()
        {
            if (!values.TryGetValue("modId",out var id)) return;
            if (section == "mods") { mods.Add(id,path); found = true; }
            if (section.StartsWith("dependencies.",StringComparison.Ordinal))
                deps.Add((path,id,values.GetValueOrDefault("versionRange",""),
                    values.GetValueOrDefault("mandatory") == "false" || values.GetValueOrDefault("type") == "optional"));
        }
        foreach (string line in new string(buffer,0,count).Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                Flush();
                values.Clear();
                section = trimmed.Trim('[',']');
                continue;
            }
            var match = Field.Match(trimmed);
            if (match.Success) values[match.Groups[1].Value] = match.Groups[2].Value.Trim();
        }
        Flush();
        return found;
    }
}
