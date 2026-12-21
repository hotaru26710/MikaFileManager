using Mika.Core;
using System.Runtime.Versioning;

namespace Mika.Tests;

[SupportedOSPlatform("windows")]
public sealed class DeletionPlanTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MikaDeletion-");
    public void Dispose() => root.Delete(true);

    Entry Create(string name)
    {
        string path = Path.Combine(root.FullName, name);
        File.WriteAllText(path, name);
        return new(path, false, "");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReplacementAfterSelectionStopsBeforeAnyDelete(bool permanent, bool folder)
    {
        var first = Create("first");
        var last = folder ? new Entry(root.CreateSubdirectory("last").FullName, true, "") : Create("last");
        var plan = DeletionPlan.Capture([first, last], permanent);
        string old = last.Path + ".saved";
        if (folder)
        {
            Directory.Move(last.Path, old);
            Directory.CreateDirectory(last.Path);
        }
        else
        {
            var time = File.GetLastWriteTimeUtc(last.Path);
            File.Move(last.Path, old);
            File.WriteAllText(last.Path, "late");
            File.SetLastWriteTimeUtc(last.Path, time);
        }
        await Assert.ThrowsAsync<IOException>(() => ShellFiles.DeleteAsync(plan, 0));
        Assert.Equal("first", File.ReadAllText(first.Path));
        Assert.True(Path.Exists(old));
        Assert.True(Path.Exists(last.Path));
    }

    [Fact]
    public async Task ReplacedParentWithSameItemIsRejected()
    {
        var folder = root.CreateSubdirectory("data").FullName;
        var row = Create(Path.Combine("data", "keep"));
        var plan = DeletionPlan.Capture([row], true);
        var before = TransferJob.Identity(row.Path);
        Directory.Move(folder, folder + ".old");
        Directory.CreateDirectory(folder);
        File.Move(Path.Combine(folder + ".old", "keep"), row.Path);
        Assert.Equal(before, TransferJob.Identity(row.Path));
        await Assert.ThrowsAsync<IOException>(() => ShellFiles.DeleteAsync(plan, 0));
        Assert.True(File.Exists(row.Path));
    }

    [Fact]
    public async Task FreshListingCanAuthorizeAnUnchangedFolderAndFile()
    {
        var folder = root.CreateSubdirectory("tree");
        File.WriteAllText(Path.Combine(folder.FullName, "nested"), "item");
        Create("plain");
        var browser = new Browser(new VolumeIndex());
        await browser.Navigate(root.FullName);
        Assert.Equal(2, browser.Entries.Length);
        var plan = DeletionPlan.Capture(browser.Entries, true);
        Assert.Equal(3, plan.Count);
        plan.VerifyAll();
    }

    [Fact]
    public void StaleListOrMixedRecycleSelectionCannotAuthorizeNewItems()
    {
        var file = Create("notes");
        var old = new FileInfo(file.Path);
        var stale = file with { Bytes = old.Length, Modified = old.LastWriteTime };
        File.AppendAllText(file.Path, "changed");
        Assert.Throws<IOException>(() => DeletionPlan.Capture([stale]));
        Assert.Throws<IOException>(() => DeletionPlan.Capture([file with { Folder = true }]));
        Assert.Throws<IOException>(() => DeletionPlan.Capture([file, file]));
        Assert.Throws<IOException>(() => DeletionPlan.Capture([file, Create("other") with { OriginalPath = file.Path }]));
        Assert.Throws<IOException>(() => DeletionPlan.Capture([]));
        Assert.True(File.Exists(file.Path));
    }

    [Fact]
    public void SinkBlocksNewNamesAndStaysRejectedForTheRestOfTheBatch()
    {
        var file = Create("a");
        var other = Create("b");
        var plan = DeletionPlan.Capture([file]);
        plan.VerifyAll();
        var sink = new DeleteGuard(false, check: _ => plan.BeforeDelete(file.Path));
        Assert.Throws<IOException>(() => plan.BeforeDelete(other.Path));
        File.Move(file.Path, file.Path + ".old");
        File.WriteAllText(file.Path, "new item");
        Assert.True(sink.PreDeleteItem(0, 0) < 0);
        Assert.IsType<IOException>(sink.Rejection);
        File.Delete(file.Path);
        File.Move(file.Path + ".old", file.Path);
        Assert.True(sink.PreDeleteItem(0, 0) < 0);
    }

    sealed class ReplaceNext(Entry a, Entry b) : IProgress<int>
    {
        public string? Replaced { get; private set; }
        public void Report(int count)
        {
            if (count != 1) return;
            var next = File.Exists(a.Path) ? a : b;
            try
            {
                File.Move(next.Path, next.Path + ".old");
                File.WriteAllText(next.Path, "late");
                Replaced = next.Path;
            }
            catch (IOException) { Replaced = ""; }
        }
    }

    [Fact]
    public async Task RealShellCallbackRefusesReplacementDuringBatch()
    {
        var a = Create("a");
        var b = Create("b");
        var plan = DeletionPlan.Capture([a, b], true);
        var progress = new ReplaceNext(a, b);
        await Assert.ThrowsAsync<IOException>(() => ShellFiles.DeleteAsync(plan, 0, progress));
        Assert.False(string.IsNullOrEmpty(progress.Replaced));
        Assert.Equal("late", File.ReadAllText(progress.Replaced));
        Assert.True(File.Exists(progress.Replaced + ".old"));
    }

    [Fact]
    public async Task PartialRecycleHistoryIncludesOnlyActualShellReceipts()
    {
        var first = Create("first");
        var second = Create("second");
        var plan = DeletionPlan.Capture([first, second]);
        var progress = new ReplaceNext(first, second);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => ShellFiles.DeleteAsync(plan, 0, progress));
            Assert.Equal(1, plan.Completed);
            var partial = Assert.IsType<PathEdit>(plan.CompletedHistory());
            Assert.Equal(1, partial.Count);
            Assert.NotEqual(progress.Replaced, partial.Target(false));
            var rows = partial.MatchRecycled(await ShellFiles.ReadBinAsync());
            await ShellFiles.RestoreAsync(rows, null);
            Assert.Equal(Path.GetFileName(partial.Target(false)), File.ReadAllText(partial.Target(false)));
            Assert.Equal("late", File.ReadAllText(progress.Replaced!));
            Assert.Equal(Path.GetFileName(progress.Replaced), File.ReadAllText(progress.Replaced + ".old"));
        }
        finally
        {
            if (!File.Exists(first.Path) || !File.Exists(second.Path))
            {
                var remaining = (await ShellFiles.ReadBinAsync()).Where(row =>
                    row.OriginalPath == first.Path || row.OriginalPath == second.Path).ToArray();
                if (remaining.Length > 0) await ShellFiles.RestoreAsync(remaining, root.FullName);
            }
        }
    }

    [Fact]
    public void MissingNamesDoNotCreatePartialUndoPermissions()
    {
        var first = Create("first");
        var second = Create("second");
        var unrelated = Create("third");
        var plan = DeletionPlan.Capture([first, second]);
        File.Move(first.Path, first.Path + ".external");
        plan.Receipts.Completed = 1;
        Assert.Null(plan.CompletedHistory());
        plan.Receipts.Record(unrelated.Path);
        Assert.Null(plan.CompletedHistory());
    }

    [Fact]
    public async Task PermanentFolderDeleteCoversOnlyApprovedTree()
    {
        var folder = root.CreateSubdirectory("tree");
        File.WriteAllText(Path.Combine(folder.CreateSubdirectory("nested").FullName, "a.txt"), "child");
        var keep = Create("sibling");
        var plan = DeletionPlan.Capture([new(folder.FullName, true, "")], true);
        await ShellFiles.DeleteAsync(plan, 0);
        Assert.False(Directory.Exists(folder.FullName));
        Assert.True(File.Exists(keep.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PermanentTreeDoesNotAuthorizeAChangedOrAdditionalChild(bool extra)
    {
        var folder = root.CreateSubdirectory("approved");
        var nested = folder.CreateSubdirectory("sub");
        var path = Path.Combine(nested.FullName, "before.txt");
        File.WriteAllText(path, "before");
        var plan = DeletionPlan.Capture([new(folder.FullName, true, "")], true);
        var changed = extra ? Path.Combine(nested.FullName, "after.txt") : path;
        if (!extra) File.Move(changed, changed + ".old");
        File.WriteAllText(changed, "latest");
        Assert.Throws<IOException>(() => plan.BeforeDelete(changed));
        await Assert.ThrowsAsync<IOException>(() => ShellFiles.DeleteAsync(plan, 0));
        Assert.True(File.Exists(path));
        Assert.Equal("latest", File.ReadAllText(changed));
    }

    [Fact]
    public async Task VerifiedRecycleAndRestoreRoundTripWithOriginalIdentity()
    {
        var row = Create("document.txt");
        var before = TransferJob.Identity(row.Path);
        var plan = DeletionPlan.Capture([row]);
        var history = Assert.IsType<PathEdit>(PathEdit.CaptureDeletion([row.Path]));
        Assert.Null(plan.CompletedHistory());
        try
        {
            await ShellFiles.DeleteAsync(plan, 0);
            Assert.True(history.WasApplied());
            Assert.True(Assert.IsType<PathEdit>(plan.CompletedHistory()).WasApplied());
            var bin = history.MatchRecycled(await ShellFiles.ReadBinAsync());
            var purge = DeletionPlan.Capture(bin);
            Assert.Null(purge.CompletedHistory());
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await ShellFiles.DeleteAsync(purge, 0));
            await ShellFiles.RestoreAsync(bin, null);
            await Assert.ThrowsAsync<IOException>(() => ShellFiles.PurgeAsync(purge));
            Assert.Equal(before, TransferJob.Identity(row.Path));
        }
        finally
        {
            if (!File.Exists(row.Path))
                await ShellFiles.RestoreAsync(history.MatchRecycled(await ShellFiles.ReadBinAsync()), null);
        }
    }
}
