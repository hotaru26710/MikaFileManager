using Mika.Core;

namespace Mika.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class ShellFilesTests
{
    [Fact]
    public async Task CopyMoveRenameAndRefresh()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var destination = root.CreateSubdirectory("target").FullName;
            var a = Path.Combine(root.FullName, "a.txt");
            var b = Path.Combine(root.FullName, "b.txt");
            File.WriteAllText(a, "a");
            File.WriteAllText(b, "b");
            var model = new Browser(new VolumeIndex());
            await model.Navigate(destination);
            await model.ModifyAsync(() => ShellFiles.ExecuteAsync(FileAction.Copy, [a,b], destination, 0));
            Assert.Equal(2, model.Entries.Length);
            Assert.False(await model.ModifyAsync(() => throw new IOException("模拟传输失败")));
            Assert.Equal("模拟传输失败", model.Status);
            Assert.True(model.Idle);
            Assert.Equal(2, model.Entries.Length);
            Assert.True(File.Exists(a));
            await ShellFiles.ExecuteAsync(FileAction.Rename, [a], "renamed.txt", 0);
            var renamed = Path.Combine(root.FullName, "renamed.txt");
            Assert.False(File.Exists(a));
            await ShellFiles.ExecuteAsync(FileAction.Move, [renamed], destination, 0);
            Assert.False(File.Exists(renamed));
            Assert.Equal("a", File.ReadAllText(Path.Combine(destination, "renamed.txt")));
            await ShellFiles.ExecuteAsync(FileAction.Copy, [b], root.FullName, 0);
            Assert.Equal(2, root.GetFiles().Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task MoveToSameFolderDoesNotReportSuccessfulTransfer()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(file, "original");
            var model = new Browser(new VolumeIndex());
            await model.Navigate(root.FullName);
            var completed = await model.ModifyAsync(() =>
                ShellFiles.ExecuteAsync(FileAction.Move, [file], root.FullName, 0));
            Assert.False(completed);
            Assert.Contains("未移动", model.Status);
            Assert.Equal("original", File.ReadAllText(file));
            Assert.Single(model.Entries);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RenameNeverOverwritesAnotherItem()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var original = Path.Combine(root.FullName, "original.txt");
            var existing = Path.Combine(root.FullName, "existing.txt");
            File.WriteAllText(original, "a");
            File.WriteAllText(existing, "b");
            await Assert.ThrowsAnyAsync<IOException>(() =>
                ShellFiles.ExecuteAsync(FileAction.Rename, [original], "existing.txt", 0));
            Assert.Equal("a", File.ReadAllText(original));
            Assert.Equal("b", File.ReadAllText(existing));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void OrdinaryDeleteVetoesPermanentFallback()
    {
        var guard = new DeleteGuard(true);
        Assert.Equal(0, guard.PreDeleteItem(0x80, 0));
        Assert.True(guard.PreDeleteItem(0, 0) < 0);
        Assert.True(guard.Refused);
        Assert.Equal(0, new DeleteGuard(false).PreDeleteItem(0, 0));
    }

    [Fact]
    public async Task ConcurrentRecycleViewsOwnTheirItemsAndReadTheSameMetadata()
    {
        var root = Directory.CreateTempSubdirectory();
        string path = Path.Combine(root.FullName, $"并发-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        var edit = PathEdit.CaptureDeletion([path])!;
        var modified = File.GetLastWriteTimeUtc(path);
        var before = DateTime.UtcNow;
        try
        {
            await ShellFiles.ExecuteAsync(FileAction.Delete, [path], "", 0);
            var views = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ShellFiles.ReadBinAsync()));
            foreach (var view in views)
            {
                var item = Assert.Single(edit.MatchRecycled(view));
                Assert.False(item.Folder);
                Assert.Equal(5L, item.Bytes);
                Assert.Equal(path, item.OriginalPath);
                Assert.InRange(item.Modified!.Value.ToUniversalTime(), modified.AddSeconds(-2), modified.AddSeconds(2));
                Assert.InRange(item.Deleted!.Value.ToUniversalTime(), before.AddSeconds(-2), DateTime.UtcNow.AddSeconds(2));
            }
            var restore = ShellFiles.RestoreAsync(edit.MatchRecycled(views[0]), null);
            await Task.WhenAll(restore, ShellFiles.ReadBinAsync(), ShellFiles.ReadBinAsync());
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(path));
        }
        finally
        {
            if (!File.Exists(path)) await ShellFiles.RestoreAsync(edit.MatchRecycled(await ShellFiles.ReadBinAsync()), null);
            root.Delete(true);
        }
    }

    [Fact]
    public async Task RecycleAndRestorePreserveOriginalIdentity()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(path, "recycle fixture");
            var edit = PathEdit.CaptureDeletion([path])!;
            await ShellFiles.ExecuteAsync(FileAction.Delete, [path], "", 0);
            Assert.False(File.Exists(path));
            var rows = edit.MatchRecycled(await ShellFiles.ReadBinAsync());
            await ShellFiles.RestoreAsync(rows, null);
            Assert.Equal("recycle fixture", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PurgeOnlySelectedRecycleItemAndRestoreWithConflict()
    {
        var root = Directory.CreateTempSubdirectory("MikaPurge-");
        Entry[] rows = [];
        try
        {
            var folder = root.CreateSubdirectory("folder");
            var path = Path.Combine(root.FullName, "file.txt");
            File.WriteAllText(path, "original");
            File.WriteAllText(Path.Combine(folder.FullName, "child"), "child");
            var edit = PathEdit.CaptureDeletion([folder.FullName, path])!;
            await ShellFiles.ExecuteAsync(FileAction.Delete, [folder.FullName, path], "", 0);
            rows = edit.MatchRecycled(await ShellFiles.ReadBinAsync());
            var old = rows.Single(r => r.Folder);
            await ShellFiles.PurgeAsync([old]);
            Assert.False(Path.Exists(old.Path));
            File.WriteAllText(path, "replacement");
            await ShellFiles.RestoreAsync([rows.Single(r => !r.Folder)], null);
            Assert.Equal("replacement", File.ReadAllText(path));
            Assert.Contains(root.GetFiles(), f => File.ReadAllText(f.FullName) == "original");
        }
        finally
        {
            var remaining = rows.Where(row => Path.Exists(row.Path)).ToArray();
            if (remaining.Length > 0) await ShellFiles.RestoreAsync(remaining, root.FullName);
            root.Delete(true);
        }
    }

    [Fact]
    public async Task PermanentDeleteOnlyRemovesSpecifiedFixture()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "page.htm");
            var companion = root.CreateSubdirectory("page_files");
            File.WriteAllText(path, "test");
            File.WriteAllText(Path.Combine(companion.FullName, "keep"), "keep");
            await ShellFiles.ExecuteAsync(FileAction.PermanentDelete, [path], "", 0);
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(Path.Combine(companion.FullName, "keep")));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("Windows.Delete", "delete")]
    [InlineData("cut", "cut")]
    [InlineData("CopyTo", "copyto")]
    [InlineData("paste", "paste")]
    [InlineData("properties", "properties")]
    [InlineData("Windows.Properties", "properties")]
    [InlineData("vendor.delete", null)]
    public void ShellFileCommandsRouteByCanonicalVerb(string verb, string? expected)
        => Assert.Equal(expected, SystemMenu.FileVerb(verb));

    [Theory]
    [InlineData("NUL.tar.gz")]
    [InlineData("con.in.txt")]
    [InlineData("con .txt")]
    [InlineData("COM¹")]
    [InlineData("Lpt².txt")]
    [InlineData("LPT³.test")]
    [InlineData("CONIN$.txt")]
    [InlineData("CONOUT$")]
    [InlineData("a:b")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("dir/file")]
    public void LocalEntryPointsRejectInvalidLeavesBeforeWriting(string name)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var original = Path.Combine(root.FullName, "file.txt");
            Assert.False(LocalFiles.ValidName(name));
            Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Rename, [original], name));
            Assert.Throws<IOException>(() => ExplorerFiles.CreateText(root.FullName, name));
            Assert.Throws<IOException>(() => LocalFiles.CreateDirectoryExclusive(root.FullName, name));
            Assert.Empty(root.EnumerateFileSystemInfos());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void LocalNamesAllowDotfilesLiteralTokensAndUnicodeScalars()
    {
        foreach (var name in new[] { ".env", "COM10", "LPT0.txt", "🗂️归档", "NUL-backup", "a.{n}.zip", new string('x', 255) })
            Assert.True(LocalFiles.ValidName(name));
        Assert.False(LocalFiles.ValidName(new string('x', 256)));
        Assert.False(LocalFiles.ValidName("a\ud800file"));
        Assert.False(LocalFiles.ValidName("\udc00"));
    }

    [Fact]
    public async Task CapturedSingleRenameKeepsProofAfterCollisionAndSubstitution()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var original = Path.Combine(root.FullName, "a.txt");
            File.WriteAllText(original, "original");
            var batch = BatchRename.Capture([new Entry(original, false, "")]);
            var taken = Path.Combine(root.FullName, "taken.txt");
            File.WriteAllText(taken, "taken");
            var first = await ShellFiles.RenameAsync(batch, "taken.txt");
            Assert.NotNull(first.Error);
            Assert.Null(first.History);
            Assert.Equal("taken", File.ReadAllText(taken));
            File.Move(original, original + ".old");
            File.WriteAllText(original, "another");
            var result = await ShellFiles.RenameAsync(batch, "literal-{n}");
            Assert.NotNull(result.Error);
            Assert.Null(result.History);
            Assert.False(File.Exists(Path.Combine(root.FullName, "literal-{n}")));
            Assert.Equal("another", File.ReadAllText(original));
            Assert.Equal("original", File.ReadAllText(original + ".old"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RejectInvalidTargets()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Rename, [path], @"..\escape"));
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Copy, [path], path));
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Move, [Path.GetDirectoryName(path)!], path));
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Delete, [Path.GetPathRoot(path)!], ""));
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.PermanentDelete, [Path.Combine(path, "..")], ""));
    }
}
