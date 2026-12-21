using Mika.Core;
using System.IO.Compression;

namespace Mika.Tests;

public class ExplorerTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void ContextVerbInstallsUpdatesAndRemovesOnlyInAnIsolatedVolatileKey()
    {
        if (!OperatingSystem.IsWindows()) return;
        var id = @"Software\Mika.Tests." + Guid.NewGuid().ToString("N");
        using var keys = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(id, true, Microsoft.Win32.RegistryOptions.Volatile);
        try
        {
            var exe = Path.Combine(root, "测试 路径", "Mika.App.exe");
            using var shell = keys.CreateSubKey(@"Directory\shell", true, Microsoft.Win32.RegistryOptions.Volatile);
            shell.SetValue(null, "default-verb");
            ExplorerIntegration.Configure(keys, exe, true, Microsoft.Win32.RegistryOptions.Volatile);
            Assert.True(ExplorerIntegration.IsCurrent(keys, exe));
            using (var command = keys.OpenSubKey(@"Directory\Background\shell\Mika.FileManager\command"))
                Assert.Equal($"\"{exe}\" --open-folder \"%V\\.\"", command!.GetValue(null));
            var updated = Path.Combine(root, "Mika.App.exe");
            ExplorerIntegration.Configure(keys, updated, true, Microsoft.Win32.RegistryOptions.Volatile);
            Assert.True(ExplorerIntegration.IsCurrent(keys, updated));
            ExplorerIntegration.Configure(keys, updated, false);
            Assert.False(ExplorerIntegration.IsCurrent(keys, updated));
            Assert.Null(shell.OpenSubKey("Mika.FileManager"));
            Assert.Equal("default-verb", shell.GetValue(null));
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(id, false); }
    }

    [Fact]
    public void RecycleMatchUsesIdentityAndRejectsConflicts()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = ExplorerFiles.CreateText(root, "original");
        var old = ExplorerFiles.CreateText(root, "older");
        var edit = PathEdit.CaptureDeletion([path]);
        Assert.NotNull(edit);
        var moved = Path.Combine(root, "recycled.txt");
        File.Move(path, moved);
        Assert.True(edit.WasApplied());
        var wrong = new Entry(old, false, "") { OriginalPath = path };
        var correct = new Entry(moved, false, "") { OriginalPath = path };
        Assert.Same(correct, Assert.Single(edit.MatchRecycled([wrong, correct])));
        Assert.Throws<IOException>(() => { if (OperatingSystem.IsWindows()) edit.MatchRecycled([wrong]); });
        File.WriteAllText(path, "new");
        Assert.Throws<IOException>(() => { if (OperatingSystem.IsWindows()) edit.MatchRecycled([correct]); });
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void ReplayMovesFilesAndFoldersAndPreflightsConflicts()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateDirectory(Path.Combine(root, "子目录")).FullName;
        var original = ExplorerFiles.CreateText(root, "你好");
        var renamed = Path.Combine(dir, "新名称.txt");
        var folder = Directory.CreateDirectory(Path.Combine(root, "资料")).FullName;
        var nested = Path.Combine(dir, "文件夹");
        var edit = PathEdit.Capture([(original, renamed), (folder, nested)]);
        Assert.NotNull(edit);
        File.Move(original, renamed);
        Directory.Move(folder, nested);
        Assert.True(edit.WasApplied());
        Directory.CreateDirectory(folder);
        Assert.Throws<IOException>(() => { if (OperatingSystem.IsWindows()) edit.Replay(false); });
        Assert.True(File.Exists(renamed));
        Directory.Delete(folder);
        edit.Replay(false);
        Assert.True(File.Exists(original));
        Assert.True(Directory.Exists(folder));
        edit.Replay(true);
        Assert.True(edit.WasApplied());
        File.Move(renamed, renamed + ".old");
        File.WriteAllText(renamed, "替换文件");
        Assert.Throws<IOException>(() => { if (OperatingSystem.IsWindows()) edit.Replay(false); });
        Assert.Equal("替换文件", File.ReadAllText(renamed));
        Assert.True(Directory.Exists(nested));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CaseOnlyRenameCanUndoAndRedo(bool folder)
    {
        if (!OperatingSystem.IsWindows()) return;
        var original = Path.Combine(root, "Notes");
        var renamed = Path.Combine(root, "NOTES");
        if (folder) Directory.CreateDirectory(original);
        else File.WriteAllText(original, "text");
        var edit = PathEdit.Capture([(original, renamed)])!;
        Assert.False(edit.WasApplied());
        await ShellFiles.ExecuteAsync(FileAction.Rename, [original], "NOTES", 0);
        Assert.True(edit.WasApplied());
        edit.Replay(false);
        Assert.Equal(original, Assert.Single(Directory.GetFileSystemEntries(root)));
        edit.Replay(true);
        Assert.Equal(renamed, Assert.Single(Directory.GetFileSystemEntries(root)));
    }

    [Fact]
    public void MoveHistoryUsesNumberedDestinationAndExcludesSkippedItems()
    {
        if (!OperatingSystem.IsWindows()) return;
        var destination = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        var a = ExplorerFiles.CreateText(root, "a");
        var b = ExplorerFiles.CreateText(root, "b");
        var originalA = ExplorerFiles.CreateText(destination, "a");
        var originalB = ExplorerFiles.CreateText(destination, "b");
        var capture = PathEdit.CaptureMoves([a, b], destination)!;
        var moved = new TransferJob(new(a, destination, true, Conflict.KeepBoth, true, 0));
        var skipped = new TransferJob(new(b, destination, true, Conflict.Skip, true, 0));
        moved.Run();
        skipped.Run();
        moved.State = "完成";
        skipped.State = "含跳过";
        var edit = capture.CompletedMoves([moved, skipped])!;
        Assert.Equal(1, edit.Count);
        Assert.NotEqual(originalA, edit.Source(false));
        edit.Replay(false);
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
        Assert.True(File.Exists(originalA));
        Assert.True(File.Exists(originalB));
        edit.Replay(true);
        File.Move(moved.ResultPath!, moved.ResultPath! + ".old");
        File.WriteAllText(moved.ResultPath!, "replacement");
        Assert.Null(capture.CompletedMoves([moved, skipped]));
        Assert.Throws<IOException>(() => { if (OperatingSystem.IsWindows()) edit.Replay(false); });
        Assert.Equal("replacement", File.ReadAllText(moved.ResultPath!));
    }

    [Fact]
    public async Task WindowsBuildsSystemMenuForMultipleSelections()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = ExplorerFiles.CreateText(root, "一");
        var second = ExplorerFiles.CreateText(root, "二");
        var folder = Directory.CreateDirectory(Path.Combine(root, "资料 & records")).FullName;
        var third = Path.Combine(root, "résumé #1.txt");
        File.WriteAllText(third, "same");
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                Assert.True(SystemMenu.Build(0, [first], false, false) > 0);
                Assert.True(SystemMenu.Build(0, [first, second], true, false) > 0);
                Assert.True(SystemMenu.Build(0, [first, folder, third], false, false) > 0);
                Assert.True(SystemMenu.Build(0, [folder, second, first], true, false) > 0);
                foreach (var invalid in new[] { ".", "..", "other\0.txt" })
                {
                    Assert.Throws<IOException>(() =>
                    {
                        if (OperatingSystem.IsWindows()) SystemMenu.Build(0, [first, Path.Combine(root, invalid)], false, false);
                    });
                }
                Assert.Throws<IOException>(() =>
                {
                    if (OperatingSystem.IsWindows()) SystemMenu.Build(0, [first, Path.Combine(root, "other", "二.txt")], false, false);
                });
                result.SetResult();
            }
            catch (Exception ex) { result.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var canceled = SystemMenu.ShowAsync(0, [first], false, _ => throw new Exception("unexpected verb"), new(true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
    }

    [Fact]
    public async Task HistoryJumpPreservesIntermediatePathsAndFailuresDoNotPop()
    {
        var browser = new Browser(new());
        var a = Directory.CreateDirectory(Path.Combine(root, "a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(root, "b")).FullName;
        await browser.Navigate(root);
        await browser.Navigate(a);
        await browser.Navigate(b);
        await browser.JumpHistory(true, 1, root);
        Assert.Equal(root, browser.Current);
        Assert.Equal(new[] { a, b }, browser.Snapshot().Forward);
        await browser.JumpHistory(false, 1, b);
        Assert.Equal(b, browser.Current);
        Directory.Delete(a);
        await browser.JumpHistory(true, 0, a);
        Assert.Equal(b, browser.Current);
        Assert.NotEmpty(browser.Error);
        Assert.Equal(new[] { a, root }, browser.Snapshot().Back);
    }

    [Fact]
    public async Task PrefixSearchWrapsAndDisplayNamesKeepDangerousSuffixes()
    {
        var name = ExplorerFiles.CreateText(root, "alpha");
        ExplorerFiles.CreateText(root, "another");
        var browser = new Browser(new());
        await browser.Navigate(root);
        Assert.Equal(1, browser.FindPrefix("A", 1));
        Assert.Equal(0, browser.FindPrefix("alp", 1));
        Assert.Equal(-1, browser.FindPrefix("missing", 0));
        Assert.Equal("alpha", new Entry(name, false, "").DisplayName(false));
        Assert.Equal("alpha.txt.exe", new Entry(name + ".exe", false, "").DisplayName(false));
        Assert.Equal("alpha.txt", new Entry(name, true, "").DisplayName(false));
        Assert.Equal(".txt", new Entry(Path.Combine(root, ".txt"), false, "").DisplayName(false));
    }

    [Fact]
    public async Task FolderShortcutOpensInTheSameBrowser()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateDirectory(Path.Combine(root, "快捷方式目标")).FullName;
        var shortcut = ShellLink.Create(new(dir, true, ""), "打开目录");
        Assert.Equal(dir, ShellLink.Target(shortcut));
        var browser = new Browser(new());
        await browser.Navigate(root);
        await browser.Open(browser.Entries.Single(e => !e.Folder));
        Assert.Equal(dir, browser.Current);
        Assert.True(browser.CanBack);
    }

    [Fact]
    public async Task ViewPreferencesSurviveSessionAndFailedRestore()
    {
        var browser = new Browser(new()) { ShowHidden = false };
        await browser.Navigate(root);
        await browser.SortAsync("Date");
        var saved = browser.Snapshot() with { ViewMode = 2 };
        var json = System.Text.Json.JsonSerializer.Serialize(saved);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<NavigationState>(json)!;
        Assert.Equal(2, loaded.ViewMode);
        var other = new Browser(new());
        await other.Restore(loaded);
        Assert.False(other.ShowHidden);
        Assert.Equal("Date", other.SortColumn);
        Assert.True(other.Descending);
        await other.Restore(new(Path.Combine(root, "missing"), [], [], null));
        Assert.False(other.ShowHidden);
        Assert.Equal("Date", other.SortColumn);
    }

    [Fact]
    public async Task AddressResolvesRelativeFilesAndHiddenView()
    {
        var path = ExplorerFiles.CreateText(root, "示例");
        var model = new Browser(new());
        await model.Navigate(root);
        Entry? selected = null;
        model.FileLocated += row => selected = row;
        model.Address = "\".\\示例.txt\"";
        await model.GoCommand.ExecuteAsync(null);
        Assert.Equal(path, selected?.Path);
        Assert.False(Assert.Single(model.Entries).IsHidden);
        File.SetAttributes(path, FileAttributes.Hidden);
        model.ShowHidden = false;
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Empty(model.Entries);
        model.ShowHidden = true;
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(model.Entries).IsHidden);
    }

    [Fact]
    public async Task ZipRoundTripKeepsEmptyFoldersAndNeverReplaces()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "中文")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "empty"));
        var path = ExplorerFiles.CreateText(folder, "测试");
        File.WriteAllText(path, "原始数据");
        Assert.Throws<IOException>(() => ExplorerFiles.CreateText(folder, "测试.txt"));
        var entries = new Entry[] { new(folder, true, "") };
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExplorerFiles.CompressAsync(root, "test", entries, cancelled.Token));
        var zip = await ExplorerFiles.CompressAsync(root, "test", entries);
        await Assert.ThrowsAsync<IOException>(() => ExplorerFiles.CompressAsync(root, "test", entries));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExplorerFiles.ExtractAsync(zip, "结果", cancelled.Token));
        var result = await ExplorerFiles.ExtractAsync(zip, "结果");
        Assert.True(Directory.Exists(Path.Combine(result, "中文", "empty")));
        Assert.Equal("原始数据", File.ReadAllText(Path.Combine(result, "中文", "测试.txt")));
        await Assert.ThrowsAsync<IOException>(() => ExplorerFiles.ExtractAsync(zip, "结果"));
        Assert.Equal(3, Directory.GetFileSystemEntries(root).Length);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("folder\\..\\escape.txt")]
    [InlineData("normal.txt:stream")]
    public async Task RejectsTraversalAndStreams(string name)
    {
        var path = Path.Combine(root, "bad.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) zip.CreateEntry(name);
        await Assert.ThrowsAsync<IOException>(() => ExplorerFiles.ExtractAsync(path, "输出"));
        Assert.Single(Directory.GetFileSystemEntries(root));
        Assert.Throws<IOException>(() => ExplorerFiles.CreateText(root, "../bad"));
    }
}
