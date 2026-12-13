using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mika.Core;

public record FilterPlugin(string Id, string Name, string Version, string Author, string Description,
    string MinimumVersion, int Api, string[] Permissions, string[] Dependencies, string Entry, string Extension)
{
    public static FilterPlugin Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 16384) throw new InvalidDataException("清单过大");
        var plugin = JsonSerializer.Deserialize<FilterPlugin>(stream,new JsonSerializerOptions {
            RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException();
        plugin.Validate();
        return plugin;
    }

    public void Validate()
    {
        if (!Regex.IsMatch(Id,@"\A[a-z0-9.-]{1,80}\z") || !System.Version.TryParse(Version,out _) ||
            !System.Version.TryParse(MinimumVersion,out var min) || min > new System.Version(1,0,0) ||
            Api != 1 || Dependencies.Length != 0 || Entry != "extension" ||
            Permissions is not ["filter"] || !Regex.IsMatch(Extension,@"\A[a-zA-Z0-9]{1,16}\z") ||
            new[]{Name,Author,Description}.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("清单版本、权限、入口或参数不兼容");
    }
}

public record InstalledFilter(FilterPlugin Manifest, bool Granted)
{
    public Entry[] Run(string root, PlatformStore store, CancellationToken token)
    {
        if (!Granted || Environment.GetCommandLineArgs().Contains("--safe-mode"))
            throw new UnauthorizedAccessException("未授权或安全模式");
        Manifest.Validate();
        return new CollectionSpace(Manifest.Name,root,"ext:"+Manifest.Extension,[],[]).Resolve(store,[],token);
    }
}
