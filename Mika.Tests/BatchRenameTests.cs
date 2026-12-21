using Mika.Core;

namespace Mika.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditingTemplateDoesNotRefreshSourcePermission(bool folder)
    {
        var item = folder ? new Entry(root.CreateSubdirectory("old").FullName, true, "") : Create("old");
        var selection = BatchRename.Capture([item]);
        _ = selection.Preview("{name}-1", "", "");
        if (folder)
        {
            Directory.Move(item.Path, item.Path + ".before");
            Directory.CreateDirectory(item.Path);
        }
        else
        {
            File.Move(item.Path, item.Path + ".before");
            Create("old");
        }
        var plan = selection.Preview("{name}-2", "", "");
        var result = BatchRename.ApplyTracked(plan);
        Assert.NotNull(result.Error);
        Assert.Equal(0, result.Completed);
        Assert.Null(result.History);
        Assert.True(Path.Exists(item.Path));
        Assert.True(Path.Exists(item.Path + ".before"));
        Assert.False(Path.Exists(plan[0].Target));
    }

    [Fact]
    public void SameSourceInReplacedParentDoesNotMove()
    {
        var folder = root.CreateSubdirectory("before").FullName;
        var item = Create(Path.Combine("before", "a"));
        var plan = BatchRename.Plan([item], "{name}-2", "", "");
        Directory.Move(folder, folder + "-old");
        Directory.CreateDirectory(folder);
        File.Move(Path.Combine(folder + "-old", "a"), item.Path);
        Assert.Throws<IOException>(() => BatchRename.Apply(plan));
        Assert.True(File.Exists(item.Path));
        Assert.False(File.Exists(plan[0].Target));
    }

    [Fact]
    public void CaseOnlyRenameSupportsFilesFoldersAndReplay()
    {
        var folder = root.CreateSubdirectory("name");
        var plan = BatchRename.Plan([Create("name.txt"), new Entry(folder.FullName, true, "")], "{name}", "name", "Name");
        var result = BatchRename.ApplyTracked(plan);
        Assert.Null(result.Error);
        Assert.Equal(2, result.Completed);
        string[] Names() => Directory.GetFileSystemEntries(root.FullName).Select(path => Path.GetFileName(path)).Order().ToArray();
        Assert.Equal(["Name", "Name.txt"], Names());
        var edit = Assert.IsType<PathEdit>(result.History);
        edit.Replay(false);
        Assert.Equal(["name", "name.txt"], Names());
        edit.Replay(true);
        Assert.Equal(["Name", "Name.txt"], Names());
    }

    sealed class StopAfterFirst(CancellationTokenSource cancel) : IProgress<int>
    {
        public void Report(int value)
        {
            Assert.Equal(1, value);
            cancel.Cancel();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyPublishedChangesAreUndoableAfterStop(bool cancel)
    {
        var plan = BatchRename.Plan([Create("a"), Create("b"), Create("c")], "{n}", "", "");
        using var stop = new CancellationTokenSource();
        if (!cancel) Create("002");
        var result = BatchRename.ApplyTracked(plan, cancel ? new StopAfterFirst(stop) : null, stop.Token);
        Assert.Equal(cancel, result.Canceled);
        Assert.Equal(cancel, result.Error == null);
        Assert.Equal(1, result.Completed);
        Assert.Equal("a", File.ReadAllText(plan[0].Target));
        var edit = Assert.IsType<PathEdit>(result.History);
        Assert.Equal(1, edit.Count);
        edit.Replay(false);
        Assert.True(plan.All(step => File.Exists(step.Source.Path)));
        if (!cancel) Assert.Equal("002", File.ReadAllText(plan[1].Target));
        edit.Replay(true);
        Assert.Equal("a", File.ReadAllText(plan[0].Target));
        Assert.Equal("b", File.ReadAllText(plan[1].Source.Path));
        Assert.Equal("c", File.ReadAllText(plan[2].Source.Path));
    }

    [Fact]
    public void LargeDirectoryIdsSpanMultiplePagesAndMatchHandles()
    {
        var files = Enumerable.Range(0, 610).Select(i => Create($"图像 {i:D4} 🌊.png")).ToArray();
        var folder = root.CreateSubdirectory("图像 目录");
        var batch = BatchRename.Capture([..files, new Entry(folder.FullName, true, "")]);
        var plan = batch.Preview("{n}-{name}", "", "");
        File.Move(files[^1].Path, files[^1].Path + ".old");
        Create(files[^1].Name);
        var subset = new[] { plan[0], plan[480], plan[^1], plan[^2] };
        var result = BatchRename.ApplyTracked(subset);
        Assert.NotNull(result.Error);
        Assert.Equal(3, result.Completed);
        Assert.True(File.Exists(files[^1].Path));
        Assert.True(Directory.Exists(plan[^1].Target));
        Assert.IsType<PathEdit>(result.History).Replay(false);
        Assert.True(Directory.Exists(folder.FullName));
        Assert.True(files.All(f => File.Exists(f.Path)));
    }

    sealed class RenameParent(string folder) : IProgress<int>
    {
        public bool Blocked { get; private set; }
        public void Report(int value)
        {
            if (value != 1) return;
            try { Directory.Move(folder, folder + ".moved"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Blocked = true; }
        }
    }

    [Fact]
    public void ParentCannotMoveDuringTheBatch()
    {
        string folder = root.CreateSubdirectory("files").FullName;
        var items = new[] { Create(Path.Combine("files", "a")), Create(Path.Combine("files", "b")) };
        var plan = BatchRename.Plan(items, "{n}", "", "");
        var progress = new RenameParent(folder);
        var result = BatchRename.ApplyTracked(plan, progress);
        Assert.True(progress.Blocked);
        Assert.Null(result.Error);
        Assert.True(plan.All(step => File.Exists(step.Target)));
        Directory.Move(folder, folder + ".after");
    }

    [Fact]
    public void ExpandedNameLengthIsCheckedBeforeBuildingThePreview()
    {
        var item = Create(new string('a', 50) + ".txt");
        var pattern = string.Concat(Enumerable.Repeat("{name}", 42));
        var error = Assert.Throws<IOException>(() => BatchRename.Plan([item], pattern, "a", new string('x', 255)));
        Assert.True(error.Message.Length < 256);
        Assert.True(File.Exists(item.Path));
    }

    [Fact]
    public void CanceledSelectionAndPreviewDoNotMutateFiles()
    {
        var item = Create("a");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => BatchRename.Capture([item], stop.Token));
        var batch = BatchRename.Capture([item]);
        Assert.Throws<OperationCanceledException>(() => batch.Preview("{n}", "", "", stop.Token));
        var result = BatchRename.ApplyTracked(batch.Preview("{n}", "", ""), token: stop.Token);
        Assert.True(result.Canceled);
        Assert.Null(result.History);
        Assert.True(File.Exists(item.Path));
        Assert.Throws<IOException>(() => BatchRename.Plan([], "{n}", "", ""));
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
