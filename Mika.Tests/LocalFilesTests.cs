using Mika.Core;
using System.ComponentModel;

namespace Mika.Tests;

public sealed class LocalFilesTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    [Fact]
    public void NewFolderCannotEscapeOrReplaceExistingItems()
    {
        LocalFiles.CreateFolder(root.FullName, "安全目录");
        var path = Path.Combine(root.FullName, "安全目录");
        Assert.True(Directory.Exists(path));
        Assert.Throws<Win32Exception>(() => LocalFiles.CreateFolder(root.FullName, "安全目录"));
        foreach (var bad in new[] { "..", @"..\outside", "bad.", "dir ", "a:b", "" })
            Assert.Throws<IOException>(() => LocalFiles.CreateFolder(root.FullName, bad));
    }

    [Fact]
    public void SearchIsRecursiveRestrictedAndCancellable()
    {
        var scope = root.CreateSubdirectory("scope");
        var nested = scope.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(root.FullName, "external.txt"), "outside");
        var path = Path.Combine(nested.FullName, "a.txt");
        File.WriteAllText(path, "inside");
        var result = LocalFiles.Search(scope.FullName, _ => true, default);
        Assert.Equal(path, Assert.Single(result.Items).Path);
        Assert.False(result.Truncated);
        Assert.Throws<OperationCanceledException>(() => LocalFiles.Search(scope.FullName, _ => true, new(true)));
        foreach (var invalid in new[] { root.Root.FullName, "relative", @"\\server\share" })
            Assert.Throws<IOException>(() => LocalFiles.Scope(invalid));
    }

    [Fact]
    public void NameScanDescendsThroughUnmatchedFoldersAndReportsProgress()
    {
        var nested = root.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(nested.FullName, "测试.TXT"), "abc");
        File.WriteAllText(Path.Combine(nested.FullName, "other"), "");
        var reports = new List<SearchProgress>();
        var page = LocalFiles.Search(root.FullName, e =>
        {
            Assert.Equal("测试.TXT", e.Name);
            return e.Bytes == 3;
        }, default, true, "试.txt", reports.Add);
        Assert.Single(page.Items);
        Assert.Equal(new SearchProgress(nested.FullName, 3, 1), reports[^1]);
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
            LocalFiles.Search(root.FullName, _ => true, cancel.Token, true, "absent", _ => cancel.Cancel()));
    }

    [Fact]
    public void TreeKeepsMatchingAncestorsAndCompressesMissingLevels()
    {
        var folder = root.CreateSubdirectory("hit");
        var parent = folder.CreateSubdirectory(@"hidden\parent");
        File.WriteAllText(Path.Combine(parent.FullName, "Hit.TXT"), "");
        var page = LocalFiles.Search(root.FullName, e => e.Name.Contains("hit", StringComparison.OrdinalIgnoreCase),
            default, includeFolders: true);
        var rows = SearchRow.Build(root.FullName, page.Items).ToArray();
        Assert.Equal(new[] { root.FullName, "hit", "Hit.TXT" }, rows.Select(r => r.Label));
        Assert.Equal(1, rows[2].Level);
        Assert.Equal("省略 1 层  ›  parent", rows[2].Context);
        var files = page.Items.Where(e => SearchRow.FileType(e) == ".txt");
        var filtered = SearchRow.Build(root.FullName, files).Last();
        Assert.Equal(0, filtered.Level);
        Assert.Equal("省略 2 层  ›  parent", filtered.Context);
    }

    [Fact]
    public void GlobalTreeGroupsByVolume()
    {
        Entry[] entries = [new(@"D:\a.txt", false, ""), new(@"C:\a.txt", false, ""), new(@"C:\b", true, "")];
        var rows = SearchRow.Build(null, entries).ToArray();
        Assert.Equal(new[] { @"C:\", "a.txt", "b", @"D:\", "a.txt" }, rows.Select(r => r.Label));
        Assert.Equal("2 项", rows[0].Context);
        Assert.Equal("1 项", rows[3].Context);
    }

    [Fact]
    public void ResultsBoundedAndMarked()
    {
        for (int i = 0; i < 201; i++) File.WriteAllText(Path.Combine(root.FullName, $"{i}.txt"), "");
        var streamed = new List<Entry>();
        var page = LocalFiles.Search(root.FullName, _ => true, default, found: streamed.Add);
        Assert.Equal(page.Items, streamed);
        Assert.True(page.Truncated);
        Assert.Equal(200, page.Items.Count);
    }

    [Fact]
    public void WorkspaceReferencesNeverModifyOriginals()
    {
        var path = Path.Combine(root.FullName, "report.txt");
        File.WriteAllText(path, "original");
        var entry = new Entry(path, false, "");
        var workspace = new Workspace();
        workspace.Pin([entry, entry]);
        workspace.Unpin(Assert.Single(workspace.Items));
        Assert.Empty(workspace.Items);
        Assert.Equal("original", File.ReadAllText(path));
    }
}
