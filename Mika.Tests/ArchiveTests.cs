using System.Buffers.Binary;
using System.IO.Compression;
using Mika.Core;

namespace Mika.Tests;

public sealed class ArchiveTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MikaZip-");
    public void Dispose() => root.Delete(true);

    string Archive(params (string Name, byte[] Data)[] items)
    {
        string path = Path.Combine(root.FullName, "sample.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in items)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(data);
        }
        return path;
    }

    [Fact]
    public async Task DamagedPayloadCannotBePublished()
    {
        string path = Archive(("part.bin", [1, 2, 3, 4]));
        var data = File.ReadAllBytes(path);
        int offset = 30 + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(26)) +
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28));
        Assert.Equal(1, data[offset]);
        data[offset] = 9;
        File.WriteAllBytes(path, data);
        var failure = await Record.ExceptionAsync(() => ExplorerFiles.ExtractAsync(path, "result"));
        Assert.True(failure is IOException or InvalidDataException,
            $"Runtime {Environment.Version} did not reject a ZIP payload with a different CRC-32");
        Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(root.FullName)));
    }

    [Fact]
    public async Task ExtractedFilesKeepTheWindowsZoneButNotUnrelatedStreams()
    {
        string archive = Archive(("docs/a.txt", [1]), ("empty", []));
        const string marker = "[ZoneTransfer]\r\nZoneId=3\r\n";
        File.WriteAllText(archive + ":Zone.Identifier", marker);
        File.WriteAllText(archive + ":private", "not for the extracted file");
        var output = await ExplorerFiles.ExtractAsync(archive, "download");
        foreach (string path in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
        {
            Assert.Equal(marker, File.ReadAllText(path + ":Zone.Identifier"));
            Assert.Equal([":Zone.Identifier:$DATA"], TransferJob.NamedStreams(path));
        }
        Assert.Equal("not for the extracted file", File.ReadAllText(archive + ":private"));
    }

    [Fact]
    public void ZoneChangeBeforePublicationRetainsUnrecognizedFiles()
    {
        using var zip = ZipFile.OpenRead(Archive(("item", [1])));
        using var zone = new MemoryStream("[ZoneTransfer]\r\nZoneId=3\r\n"u8.ToArray());
        using var stage = new ExplorerFiles.ZipStaging(root.FullName, zone);
        stage.Extract("item", zip.Entries[0], new byte[512], default);
        var file = Path.Combine(stage.DirectoryPath, "item");
        File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=4\r\n");
        var failure = Assert.Throws<IOException>(() => stage.Publish(Path.Combine(root.FullName, "result"), default));
        Assert.Throws<IOException>(() => stage.Cleanup(failure));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData("NUL.archive.txt")]
    [InlineData("safe/Lpt².txt")]
    [InlineData("folder/child. ")]
    [InlineData("file. ")]
    [InlineData("a/./../outside")]
    [InlineData("C:other")]
    [InlineData("/absolute.bin")]
    [InlineData(@"\\server\share\path")]
    [InlineData("file:stream")]
    public async Task InvalidWindowsPathsNeverReachStaging(string name)
    {
        var zip = Archive(("valid/data.txt", [1]), (name, [2]));
        await Assert.ThrowsAsync<IOException>(() => ExplorerFiles.ExtractAsync(zip, "output"));
        Assert.Equal(zip, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Theory]
    [InlineData("A.txt", "a.txt")]
    [InlineData("folder/name.txt", @"folder\name.txt")]
    [InlineData("file", "file/child")]
    [InlineData("file/child", "file")]
    public async Task AliasAndTypeCollisionsFailBeforePublication(string first, string second)
    {
        var zip = Archive((first, [1]), (second, [2]));
        await Assert.ThrowsAsync<IOException>(() => ExplorerFiles.ExtractAsync(zip, "output"));
        Assert.Equal(zip, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Fact]
    public async Task StandardSeparatorsUnicodeAndEmptyMembersRoundTrip()
    {
        var data = new byte[900000];
        new Random(100).NextBytes(data);
        var path = Archive(("./", []), ("./文档/目录/", []), ("文档/目录/empty", []),
            (@"文档\照片🌊.jpg", data), ("文档/./.env", [9]));
        var actual = await ExplorerFiles.ExtractAsync(path, "result");
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(actual, "文档", "照片🌊.jpg")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(actual, "文档", "目录", "empty")));
        Assert.Equal(9, File.ReadAllBytes(Path.Combine(actual, "文档", ".env")).Single());
        Assert.Equal(2, root.GetFileSystemInfos().Length);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("extra")]
    [InlineData("conflict")]
    [InlineData("cancel")]
    public async Task BriefOpenReaderRequiresFreshChecksBeforePublication(string action)
    {
        var archive = Archive(("file.txt", [1, 2, 3]));
        using var zip = ZipFile.OpenRead(archive);
        using var stop = new CancellationTokenSource();
        string target = Path.Combine(root.FullName, "result");
        string extra;
        using (var stage = new ExplorerFiles.ZipStaging(root.FullName))
        {
            stage.Extract("file.txt", zip.Entries[0], new byte[512], default);
            extra = Path.Combine(stage.DirectoryPath, "external.txt");
            // A child opened for reading permits verification but blocks the directory rename.
            using var reader = File.OpenRead(Path.Combine(stage.DirectoryPath, "file.txt"));
            var release = ReleaseReader();
            async Task ReleaseReader()
            {
                await Task.Delay(40).ConfigureAwait(false);
                if (action == "extra") File.WriteAllText(extra, "external");
                if (action == "conflict") File.WriteAllText(target, "late");
                if (action == "cancel") stop.Cancel();
                reader.Dispose();
            }
            var error = Record.Exception(() => stage.Publish(target, stop.Token));
            await release;
            if (action == "release") Assert.Null(error);
            else
            {
                if (action == "cancel") Assert.IsType<OperationCanceledException>(error);
                else Assert.IsType<IOException>(error);
                if (action == "extra") Assert.Throws<IOException>(() => stage.Cleanup(error!));
                else stage.Cleanup(error!);
            }
        }
        if (action == "release") Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(target, "file.txt")));
        else Assert.False(Directory.Exists(target));
        if (action == "extra") Assert.Equal("external", File.ReadAllText(extra));
        if (action == "conflict") Assert.Equal("late", File.ReadAllText(target));
        Assert.Equal(action == "cancel" ? 1 : 2, root.GetFileSystemInfos().Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptFinalEntryRollsBackOwnedNestedFiles(bool downloaded)
    {
        var path = Archive(("first/second/ok.txt", [7]), ("broken.txt", [1, 2, 3]));
        var data = File.ReadAllBytes(path);
        int directory = data.AsSpan().IndexOf("PK\u0001\u0002"u8);
        Assert.True(directory > 0);
        data[directory - 1] ^= 1;
        File.WriteAllBytes(path, data);
        if (downloaded) File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        var error = await Record.ExceptionAsync(() => ExplorerFiles.ExtractAsync(path, "output"));
        Assert.True(error is IOException or InvalidDataException);
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task IncorrectDeclaredLengthCannotPublish(int length)
    {
        var path = Archive(("data", [1, 2, 3]));
        var bytes = File.ReadAllBytes(path);
        int directory = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        Assert.True(directory > 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(directory + 24), length);
        File.WriteAllBytes(path, bytes);
        var error = await Record.ExceptionAsync(() => ExplorerFiles.ExtractAsync(path, "output"));
        Assert.True(error is IOException or InvalidDataException);
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Theory]
    [InlineData(0xa0000000u)]
    [InlineData((uint)FileAttributes.ReparsePoint)]
    [InlineData((uint)FileAttributes.Directory)]
    public async Task UnsupportedLinkOrDirectoryMetadataIsRejected(uint flags)
    {
        string path = Archive(("member", [2]));
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            zip.Entries.Single().ExternalAttributes = unchecked((int)flags);
        await Assert.ThrowsAsync<IOException>(() => ExplorerFiles.ExtractAsync(path, "output"));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Fact]
    public async Task ExcessiveImplicitDirectoriesCannotExhaustStagingResources()
    {
        var path = Archive((string.Concat(Enumerable.Repeat("d/", 30000)) + "item", [2]));
        await Assert.ThrowsAsync<IOException>(() => ExplorerFiles.ExtractAsync(path, "output"));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Theory]
    [InlineData("new")]
    [InlineData("same-name")]
    [InlineData("edit")]
    [InlineData("stream")]
    [InlineData("folder")]
    public void CleanupPreservesNewOrChangedObjects(string change)
    {
        var path = Archive(("item", [4, 5, 6]));
        using var zip = ZipFile.OpenRead(path);
        string keep;
        using (var stage = new ExplorerFiles.ZipStaging(root.FullName))
        {
            stage.AddFolder("sub");
            string relative = Path.Combine("sub", "item");
            keep = Path.Combine(stage.DirectoryPath, relative);
            stage.Extract(relative, zip.Entries[0], new byte[512], default);
            stage.Extract("other", zip.Entries[0], new byte[512], default);
            if (change == "new") keep = Path.Combine(stage.DirectoryPath, "extra");
            if (change == "same-name") File.Move(keep, keep + ".prior");
            if (change == "stream") keep += ":extra";
            if (change == "folder")
            {
                var directory = Path.GetDirectoryName(keep)!;
                Directory.Move(directory, directory + "-old");
                Directory.CreateDirectory(directory);
            }
            File.WriteAllBytes(keep, [7, 8, 9]);
            var failure = Assert.Throws<IOException>(() => stage.Publish(Path.Combine(root.FullName, "result"), default));
            var error = Assert.Throws<IOException>(() => stage.Cleanup(failure));
            Assert.Contains(stage.DirectoryPath, error.Message);
            Assert.False(File.Exists(Path.Combine(stage.DirectoryPath, "other")));
        }
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(keep));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "result")));
    }

    [Fact]
    public void MissingMemberCannotPublishAnIncompleteTree()
    {
        var path = Archive(("item", [1]));
        using var zip = ZipFile.OpenRead(path);
        using (var stage = new ExplorerFiles.ZipStaging(root.FullName))
        {
            stage.Extract("item", zip.Entries[0], new byte[512], default);
            File.Delete(Path.Combine(stage.DirectoryPath, "item"));
            var failure = Assert.Throws<IOException>(() => stage.Publish(Path.Combine(root.FullName, "result"), default));
            stage.Cleanup(failure);
        }
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelOrLateConflictLeavesOnlyOriginalItems(bool cancel)
    {
        var path = Archive(("item", [1]));
        using var zip = ZipFile.OpenRead(path);
        var target = Path.Combine(root.FullName, "result");
        using (var stage = new ExplorerFiles.ZipStaging(root.FullName))
        {
            stage.Extract("item", zip.Entries[0], new byte[512], default);
            File.WriteAllText(target, "late");
            var error = Record.Exception(() => stage.Publish(target, new CancellationToken(cancel)));
            if (cancel) Assert.IsType<OperationCanceledException>(error);
            else Assert.IsType<IOException>(error);
            stage.Cleanup(error!);
        }
        Assert.Equal("late", File.ReadAllText(target));
        Assert.Equal(2, root.GetFileSystemInfos().Length);
    }
}
