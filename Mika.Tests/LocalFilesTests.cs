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
    public void ResultsBoundedAndMarked()
    {
        for (int i = 0; i < 201; i++) File.WriteAllText(Path.Combine(root.FullName, $"{i}.txt"), "");
        var page = LocalFiles.Search(root.FullName, _ => true, default);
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
