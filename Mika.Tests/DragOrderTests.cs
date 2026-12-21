using Mika.Core;

namespace Mika.Tests;

public sealed class DragOrderTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    readonly Browser browser = new(new VolumeIndex());

    public void Dispose() => root.Delete(true);

    async Task Prepare()
    {
        foreach (string name in new[] { "a.txt", "b.md", "c.txt", "d.txt", "e.md" })
            File.WriteAllText(Path.Combine(root.FullName, name), name);
        await browser.Navigate(root.FullName);
    }

    string Order => string.Concat(browser.Entries.Select(x => x.Name[0]));

    [Theory]
    [InlineData(false, 16, DropZone.Before)]
    [InlineData(false, 17, DropZone.After)]
    [InlineData(true, 7, DropZone.Before)]
    [InlineData(true, 8, DropZone.Folder)]
    [InlineData(true, 25, DropZone.Folder)]
    [InlineData(true, 26, DropZone.After)]
    public void FolderCenterIsSeparateFromInsertionEdges(bool folder, int y, DropZone expected)
        => Assert.Equal(expected, DropTarget.Hit(folder, y, 34));

    [Theory]
    [InlineData(@"C:\", @"c:\out", false, false, false, DropEffect.Move)]
    [InlineData(@"C:\", @"D:\out", false, false, false, DropEffect.Copy)]
    [InlineData(@"C:\", @"C:\out", true, false, false, DropEffect.Copy)]
    [InlineData(@"C:\", @"D:\out", false, true, false, DropEffect.Move)]
    [InlineData(@"C:\", @"C:\out", true, true, false, DropEffect.Link)]
    [InlineData(@"C:\", @"D:\out", false, false, true, DropEffect.Link)]
    [InlineData(null, @"D:\out", false, false, false, DropEffect.Copy)]
    [InlineData(null, @"D:\out", false, true, false, DropEffect.Move)]
    [InlineData(@"\\host\share", @"\\host\share\out", false, false, false, DropEffect.Move)]
    [InlineData(@"\\host\share", @"\\host\other\out", false, false, false, DropEffect.Copy)]
    public void PreviewAndDropShareModifierRules(string? source, string target, bool ctrl, bool shift, bool alt, DropEffect expected)
        => Assert.Equal(expected, DropTarget.Effect(source, target, ctrl, shift, alt));

    [Fact]
    public void DestinationBarRejectsVirtualLocationsDescendantsAndRedundantMoves()
    {
        var folder = root.CreateSubdirectory("work");
        var sibling = root.CreateSubdirectory("workshop");
        var rows = new[] { new Entry(folder.FullName, true, "") };
        Assert.False(DropTarget.CanTransferTo(rows, Browser.Bin, false));
        Assert.False(DropTarget.CanTransferTo(rows, Browser.Computer, true));
        Assert.False(DropTarget.CanTransferTo(rows, folder.FullName, true));
        Assert.False(DropTarget.CanTransferTo(rows, Path.Combine(folder.FullName, "child"), false));
        Assert.False(DropTarget.CanTransferTo(rows, root.FullName, true));
        Assert.True(DropTarget.CanTransferTo(rows, root.FullName, false));
        Assert.True(DropTarget.CanTransferTo(rows, sibling.FullName, true));
    }

    [Fact]
    public void MixedSelectionsCannotDefaultToMove()
    {
        Assert.Null(DropTarget.CommonRoot([]));
        Assert.Null(DropTarget.CommonRoot([new(@"C:\one", false, ""), new(@"D:\two", false, "")]));
        Assert.Equal(@"C:\", DropTarget.CommonRoot([new(@"C:\one", false, ""), new(@"c:\two", true, "")]));
    }

    [Fact]
    public void DroppingShortcutsPreservesExistingFilesAndTargets()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = root.CreateSubdirectory("source");
        var output = root.CreateSubdirectory("out");
        var original = Path.Combine(output.FullName, "source.lnk");
        File.WriteAllText(original, "keep");
        var path = ShellLink.CreateIn(new(folder.FullName, true, ""), output.FullName);
        Assert.Equal("source (2).lnk", Path.GetFileName(path));
        Assert.Equal("keep", File.ReadAllText(original));
        Assert.Equal(folder.FullName, ShellLink.Target(path));
        Assert.True(Directory.Exists(folder.FullName));
    }

    [Fact]
    public async Task MovingNonAdjacentRowsPreservesDisplayOrderAndFiles()
    {
        await Prepare();
        var original = browser.Entries;
        Assert.True(browser.Reorder([original[3], original[1]], 5));
        Assert.Equal("acebd", Order);
        Assert.True(browser.TemporaryOrder);
        Assert.True(browser.Reorder([original[3], original[1]], 0));
        Assert.Equal("bdace", Order);
        Assert.True(browser.Reorder([original[1]], 3));
        Assert.Equal("dabce", Order);
        Assert.Equal("abcde", string.Concat(original.Select(x => x.Name[0])));
        foreach (var item in original) Assert.Equal(item.Name, File.ReadAllText(item.Path));
        await browser.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("abcde", Order);
        Assert.False(browser.TemporaryOrder);
        Assert.False(browser.Reorder([original[0]], 4));
    }

    [Fact]
    public async Task FilterKeepsHiddenSlotsAndReturningResetsOrder()
    {
        await Prepare();
        browser.Filter = ".txt";
        Assert.True(browser.Reorder([browser.Entries[2]], 0));
        Assert.Equal("dac", Order);
        browser.Filter = "";
        Assert.Equal("dbace", Order);
        await browser.Navigate(root.CreateSubdirectory("child").FullName);
        await browser.BackCommand.ExecuteAsync(null);
        Assert.False(browser.TemporaryOrder);
        Assert.Equal("child", browser.Entries[0].Name);
        Assert.Equal("abcde", Order[1..]);
    }

    [Fact]
    public async Task NoOpOrInvalidDropDoesNotChangeView()
    {
        await Prepare();
        var rows = browser.Entries;
        Assert.False(browser.Reorder([rows[1], rows[2]], 2));
        Assert.False(browser.Reorder([rows[1]], 2));
        Assert.False(browser.Reorder([rows[1]], -1));
        Assert.False(browser.Reorder([rows[1]], 6));
        Assert.False(browser.Reorder([], 1));
        Assert.False(browser.Reorder([rows[0], rows[0]], 4));
        Assert.Same(rows, browser.Entries);
        Assert.False(browser.TemporaryOrder);
    }
}
