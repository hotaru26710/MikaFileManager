using System.Text.Json;

namespace Mika.Core;

public static class Exchange
{
    static readonly JsonSerializerOptions Options = new()
    {
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };

    public static void Export<T>(string path,T value)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".json",StringComparison.OrdinalIgnoreCase) ||
            path.AsSpan(2).Contains(':')) throw new IOException("请提供新的本地 JSON 文件路径");
        LocalFiles.Scope(Path.GetDirectoryName(path)!,true);
        var data = JsonSerializer.SerializeToUtf8Bytes(value,Options);
        if (data.Length > 1048576) throw new IOException("超过 1 MiB");
        using var file = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(data);
    }

    static T Read<T>(string path)
    {
        PreviewReader.Validate(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > 1048576) throw new IOException("超过 1 MiB");
        return JsonSerializer.Deserialize<T>(stream,Options) ?? throw new InvalidDataException();
    }

    public static Workflow Rule(string path)
    {
        var rule = Read<Workflow>(path);
        if (rule.Action is not ("报告" or "复制" or "快照")) throw new InvalidDataException("无效动作");
        _ = new RuleCondition(rule.Query);
        return rule with { Enabled=false };
    }

    public static CollectionSpace Space(string path)
    {
        var space = Read<CollectionSpace>(path);
        static bool Local(string p) => Path.IsPathFullyQualified(p) && char.IsAsciiLetter(p[0]) && p[1]==':' &&
            !p.AsSpan(2).Contains(':') && new DriveInfo(p).DriveType == DriveType.Fixed;
        if (!Local(space.Root) || space.References.Length > 5000 ||
            space.References.Any(r => r == null || !Local(r.Path) || r.Tags.Any(string.IsNullOrEmpty)))
            throw new InvalidDataException("仅导入本地固定磁盘引用");
        if (space.Query.Length > 0) _ = new NameQuery(space.Query);
        return space with { Tabs=[] };
    }
}
