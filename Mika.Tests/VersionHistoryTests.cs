using Mika.Core;

namespace Mika.Tests;

public sealed class VersionHistoryTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MikaHistory-");
    readonly string folder;
    readonly PlatformStore store;

    public VersionHistoryTests()
    {
        folder = root.CreateSubdirectory("docs").FullName;
        store = new(root.CreateSubdirectory("store").FullName);
    }

    public void Dispose() => root.Delete(true);

    Entry FileEntry(string name = "note.txt")
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, "original");
        var file = new FileInfo(path);
        return new(path, false, "", file.LastWriteTime, file.Length);
    }

    [Fact]
    public void SavedVersionsStayWithinTheCurrentFolderAndPageByStableCursor()
    {
        var files = Enumerable.Range(0, 43).Select(i => FileEntry($"{i}.txt").Path).ToArray();
        var nested = Directory.CreateDirectory(Path.Combine(folder, "sub")).FullName;
        var nestedFile = FileEntry(@"sub\inner.txt");
        var versions = new Versions(store);
        versions.SaveBatch(files, "test", null, default);
        versions.Save(nestedFile.Path);
        var history = new VersionHistory(store, new(folder, true, ""));
        var first = history.Read(long.MaxValue, default);
        Assert.Equal(files.Reverse().Take(40), first.Items.Select(item => item.Record.Path));
        Assert.NotNull(first.Next);
        versions.Save(FileEntry("late").Path);
        var rest = history.Read(first.Next!.Value, default);
        Assert.Equal(files.Reverse().Skip(40), rest.Items.Select(item => item.Record.Path));
        Assert.Null(rest.Next);
        Assert.All(first.Items, version => Assert.Equal(8, version.Bytes));
        var child = new VersionHistory(store, new(nested, true, ""));
        var record = Assert.Single(child.Read(long.MaxValue, default).Items);
        Assert.Throws<IOException>(() => history.Restore(record.Record, default));
    }

    [Fact]
    public void SaveAndRestoreNumberACopyOrRecoverTheOriginalName()
    {
        var entry = FileEntry("文档.txt");
        var history = new VersionHistory(store, entry);
        Assert.Empty(history.Read(long.MaxValue, default).Items);
        history.Save(default);
        var record = Assert.Single(history.Read(long.MaxValue, default).Items);
        File.WriteAllText(entry.Path, "new content");
        var occupied = FileEntry("文档 (2).txt");
        var copy = history.Restore(record.Record, default);
        Assert.Equal("文档 (3).txt", Path.GetFileName(copy));
        Assert.Equal("original", File.ReadAllText(copy));
        Assert.Equal("new content", File.ReadAllText(entry.Path));
        Assert.True(File.Exists(occupied.Path));
        File.Delete(entry.Path);
        var directory = new VersionHistory(store, new(folder, true, ""));
        var deleted = Assert.Single(directory.Read(long.MaxValue, default).Items);
        Assert.Equal(entry.Path, directory.Restore(deleted.Record, default));
        Assert.Equal("original", File.ReadAllText(entry.Path));
    }

    [Fact]
    public void DirectoryAndFileReplacementInvalidateOpenVersionActions()
    {
        var entry = FileEntry();
        var history = new VersionHistory(store, entry);
        history.Save(default);
        var record = Assert.Single(history.Read(long.MaxValue, default).Items);
        File.Move(entry.Path, entry.Path + ".prior");
        FileEntry();
        Assert.Throws<IOException>(() => history.Save(default));
        var parent = new VersionHistory(store, new(folder, true, ""));
        Directory.Move(folder, folder + ".old");
        Directory.CreateDirectory(folder);
        Assert.Throws<IOException>(() => history.Restore(record.Record, default));
        Assert.Throws<IOException>(() => parent.SetProtection(true, default));
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public void ProtectionSurvivesReopenAndInheritedProtectionCannotBeDisabledFromAChild()
    {
        var entry = new Entry(folder, true, "");
        new VersionHistory(store, entry).SetProtection(true, default);
        var reopened = new VersionHistory(new PlatformStore(store.Root), entry);
        Assert.Equal(FolderProtection.On, reopened.Read(long.MaxValue, default).Protection);
        var child = new VersionHistory(store, new(Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName, true, ""));
        Assert.Equal(FolderProtection.Inherited, child.Read(long.MaxValue, default).Protection);
        Assert.Throws<IOException>(() => child.SetProtection(false, default));
        var file = FileEntry();
        new Versions(store).Protect(file.Path);
        Assert.Single(reopened.Read(long.MaxValue, default).Items);
        reopened.SetProtection(false, default);
        Assert.Equal(FolderProtection.Off, child.Read(long.MaxValue, default).Protection);
        Assert.Empty(store.List<string>("protected"));
        var parent = new VersionHistory(store, new(root.FullName, true, ""));
        Assert.Equal(FolderProtection.Unavailable, parent.Read(long.MaxValue, default).Protection);
        store.Put("protected", root.FullName, root.FullName);
        Assert.Equal(FolderProtection.On, parent.Read(long.MaxValue, default).Protection);
        parent.SetProtection(false, default);
        Assert.Empty(store.List<string>("protected"));
    }

    [Fact]
    public void MissingVersionsStayVisibleButCannotBeRestored()
    {
        var entry = FileEntry();
        var scope = new VersionHistory(store, entry);
        scope.Save(default);
        File.Delete(Assert.Single(scope.Read(long.MaxValue, default).Items).Record.Target);
        Assert.Null(Assert.Single(scope.Read(long.MaxValue, default).Items).Bytes);
        var token = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => scope.Read(long.MaxValue, token));
        Assert.Throws<OperationCanceledException>(() => scope.Save(token));
    }
}
