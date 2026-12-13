using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mika.Core;

public record ReferenceEdge(string Source, string Target, string Evidence, bool Missing, bool Optional = false);
public record DependencyGraph(List<ReferenceEdge> Edges, List<string> Skipped)
{
    public const string Limits = "仅识别部分静态引用。动态加载、加密配置、未知格式、目录外依赖和不可读文件可能遗漏。建议先备份相关项目。";
    public IEnumerable<ReferenceEdge> Incoming(string path) => Edges.Where(e => Versions.Inside(path,e.Target));
    public IEnumerable<ReferenceEdge> Mutual()
    {
        var pairs = Edges.Where(e => !e.Missing).Select(e => (e.Source,e.Target)).ToHashSet();
        return Edges.Where(e => pairs.Contains((e.Target,e.Source)));
    }
    static readonly Regex Paths = new("""["'](?<path>[^"'\r\n<>|:*?]{1,240}\.[a-zA-Z0-9]{1,12})["']""",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    static readonly Regex Imports = new(@"(?m)^\s*(?:from|import)\s+([\w.]+)",RegexOptions.NonBacktracking);
    static readonly Regex Requires = new("""(?:require\(|from\s+)["'](\.[^"']+)["']""",RegexOptions.NonBacktracking);

    public static DependencyGraph Analyze(string root, CancellationToken token)
    {
        var graph = new DependencyGraph([],[]);
        Dictionary<string,string> mods = [];
        List<(string source,string id,string version,bool optional)> deps = [];
        foreach (var file in TreeScan.Walk(root,token,e => graph.Skipped.Add(e.Message)).OfType<FileInfo>())
        {
            var path = file.FullName;
            try
            {
                if (file.Extension.Equals(".jar",StringComparison.OrdinalIgnoreCase))
                {
                    if (file.Length > 268435456) { graph.Skipped.Add(path); continue; }
                    using var archive = ZipFile.OpenRead(path);
                    var metadata = archive.GetEntry("fabric.mod.json");
                    if (metadata == null)
                    {
                        if (!ModMetadata.ReadForge(archive,path,mods,deps)) graph.Skipped.Add(path);
                        continue;
                    }
                    if (metadata.Length > 262144) { graph.Skipped.Add(path); continue; }
                    using var stream = metadata.Open();
                    using var doc = JsonDocument.Parse(stream);
                    var mod = doc.RootElement;
                    mods.Add(mod.GetProperty("id").GetString()!,path);
                    foreach (var key in new[]{"depends","suggests","recommends"})
                        if (mod.TryGetProperty(key,out var depends))
                            foreach (var dep in depends.EnumerateObject())
                                deps.Add((path,dep.Name,dep.Value.ToString(),key != "depends"));
                    continue;
                }
                var ext = file.Extension.ToLowerInvariant();
                if (ext is not (".json" or ".xml" or ".config" or ".csproj" or ".yaml" or ".yml" or ".py" or ".js" or ".ts")) continue;
                if (file.Length > 524288) { graph.Skipped.Add(path); continue; }
                var text = File.ReadAllText(path);
                void Add(string relative,string evidence)
                {
                    if (Path.IsPathRooted(relative) || relative.Contains(':')) return;
                    var target = Path.GetFullPath(relative,file.DirectoryName!);
                    if (!Versions.Inside(root,target)) { graph.Skipped.Add(path); return; }
                    if (Directory.Exists(Path.GetDirectoryName(target))) TreeScan.CheckDirectory(Path.GetDirectoryName(target)!);
                    graph.Edges.Add(new(path,target,evidence,!File.Exists(target)));
                }
                foreach (Match m in Paths.Matches(text)) Add(m.Groups["path"].Value,"引号路径 · 低置信");
                if (ext == ".py")
                    foreach (Match m in Imports.Matches(text)) Add(m.Groups[1].Value.Replace('.','/')+".py","Python 本地候选");
                if (ext is ".js" or ".ts")
                    foreach (Match m in Requires.Matches(text))
                        if (!Path.HasExtension(m.Groups[1].Value)) Add(m.Groups[1].Value+ext,"相对模块");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                or InvalidOperationException or KeyNotFoundException or ArgumentException or RegexMatchTimeoutException)
            { graph.Skipped.Add(path); }
        }
        foreach (var dep in deps)
        {
            var found = mods.TryGetValue(dep.id,out var target);
            graph.Edges.Add(new(dep.source,target ?? Path.Combine(root,"未解析模组"),
                $"模组 {dep.id} {dep.version} · 未检查版本或运行时提供项",!found,dep.optional));
        }
        return graph;
    }
}
