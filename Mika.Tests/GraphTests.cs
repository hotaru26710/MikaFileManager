using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public void ModDependencies()
    {
        void Jar(string file,string entry,string text)
        {
            using var jar = System.IO.Compression.ZipFile.Open(Path.Combine(root,file),System.IO.Compression.ZipArchiveMode.Create);
            using var writer = new StreamWriter(jar.CreateEntry(entry).Open());
            writer.Write(text);
        }
        Jar("a.jar","fabric.mod.json","""{"id":"base","depends":{"addon":"1.0"}}""");
        Jar("b.jar","META-INF/neoforge.mods.toml","""
            [[mods]]
            modId="addon"
            [[dependencies.addon]]
            modId="base"
            versionRange="[1,2)"
            type="optional"
            """);
        var graph = DependencyGraph.Analyze(root,default);
        Assert.Equal(2,graph.Mutual().Count());
        Assert.Contains(graph.Edges,e => e.Optional && e.Evidence.Contains("[1,2)"));
    }

    [Fact]
    public void ReverseReferences()
    {
        var path = Sample("main.py","import other");
        Sample("other.py","import main");
        Sample("app.csproj","<ProjectReference Include=\"missing.csproj\"/>");
        Sample("broken.jar");
        var graph = DependencyGraph.Analyze(root,default);
        Assert.Single(graph.Incoming(path));
        Assert.Single(graph.Edges,e => e.Missing);
        Assert.Single(graph.Skipped);
    }
}
