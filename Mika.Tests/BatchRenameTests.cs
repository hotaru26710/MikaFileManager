using Mika.Core;

namespace Mika.Tests;

public class BatchRenameTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    Entry Create(string name)
    {
        var path = Path.Combine(root.FullName, name);
        File.WriteAllText(path, name);
        return new(path, false, "");
    }

    [Fact]
    public void KeepsExtensionsAndDottedFolders()
    {
        var folder = root.CreateSubdirectory("old.v1");
        var plan = BatchRename.Plan([Create("old.tar.gz"), new(folder.FullName, true, "")],
            "{n}_{name}", "old", "new");
        BatchRename.Apply(plan);
        Assert.Equal("old.tar.gz", File.ReadAllText(Path.Combine(root.FullName, "001_new.tar.gz")));
        Assert.True(Directory.Exists(Path.Combine(root.FullName, "002_new.v1")));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("../{n}")]
    [InlineData("CON")]
    [InlineData("Lpt1")]
    [InlineData("")]
    [InlineData("taken")]
    public void RejectsUnsafePlan(string pattern)
    {
        Create("taken.txt");
        var a = Create("a.txt");
        Assert.Throws<IOException>(() => BatchRename.Plan([a, Create("b.txt")], pattern, "", ""));
        Assert.True(File.Exists(a.Path));
    }

    [Fact]
    public void NeverOverwritesLateConflict()
    {
        var plan = BatchRename.Plan([Create("a"), Create("b")], "{n}", "", "");
        var late = Create("002");
        Assert.Throws<IOException>(() => BatchRename.Apply(plan));
        Assert.Equal("002", File.ReadAllText(late.Path));
        Assert.True(File.Exists(plan[1].Source.Path));
    }

    [Fact]
    public async Task ReorderAfterSortPreservesEveryRow()
    {
        Create("a");
        Create("b");
        Create("c");
        var browser = new Browser(new VolumeIndex());
        await browser.Navigate(root.FullName);
        browser.Sort("Name");
        Assert.True(browser.Reorder([browser.Entries[2]], 0));
        Assert.Equal(["a", "c", "b"], browser.Entries.Select(e => e.Name));
    }
}
