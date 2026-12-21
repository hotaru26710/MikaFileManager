using System.ComponentModel;
using System.IO.Compression;
using Mika.Core;

namespace Mika.Tests;

public sealed class ZipCreationTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MikaCompress-");
    public void Dispose() => root.Delete(true);

    sealed class Reporter(Action<ArchiveProgress> onProgress) : IProgress<ArchiveProgress>
    {
        public void Report(ArchiveProgress value) => onProgress(value);
    }

    Entry Create(string name = "file.bin", int bytes = 512000)
    {
        string path = Path.Combine(root.FullName, name);
        var data = new byte[bytes];
        new Random(139).NextBytes(data);
        File.WriteAllBytes(path, data);
        return new(path, false, "");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellationDuringStreamingOrReadbackRollsBack(bool unzip, bool verify)
    {
        var source = Create();
        var archive = unzip ? await ExplorerFiles.CompressAsync(root.FullName, "source", [source]) : null;
        string[] before = Directory.GetFileSystemEntries(root.FullName);
        using var stop = new CancellationTokenSource();
        var report = new Reporter(state =>
        {
            if (state.Verifying == verify && state.Bytes > 0) stop.Cancel();
        });
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => archive == null ?
            ExplorerFiles.CompressAsync(root.FullName, "output", [source], stop.Token, report) :
            ExplorerFiles.ExtractAsync(archive, "output", stop.Token, report));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(before, Directory.GetFileSystemEntries(root.FullName));
    }

    [Fact]
    public async Task RefusesLateTargetAndKeepsOriginal()
    {
        var source = Create();
        string target = Path.Combine(root.FullName, "output.zip");
        string? attempted = null;
        var report = new Reporter(state =>
        {
            if (!state.Verifying || attempted != null) return;
            attempted = Assert.Single(Directory.GetFiles(root.FullName, "*.part"));
            Assert.Throws<IOException>(() => File.Move(attempted, attempted + ".swapped"));
            File.WriteAllText(target, "late");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            ExplorerFiles.CompressAsync(root.FullName, "output", [source], progress: report));
        Assert.NotNull(attempted);
        Assert.Equal("late", File.ReadAllText(target));
        Assert.False(File.Exists(attempted));
        Assert.True(File.Exists(source.Path));
    }

    [Fact]
    public async Task UnexpectedStreamIsRetainedAndReported()
    {
        var source = Create();
        string? staged = null;
        var report = new Reporter(state =>
        {
            if (!state.Verifying || staged != null) return;
            staged = Assert.Single(Directory.GetFiles(root.FullName, "*.part"));
            using var stream = File.Open(staged + ":additional", FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
            stream.WriteByte(7);
        });
        var error = await Assert.ThrowsAsync<IOException>(() =>
            ExplorerFiles.CompressAsync(root.FullName, "output", [source], progress: report));
        Assert.NotNull(staged);
        Assert.Contains(staged, error.Message);
        Assert.Equal(7, File.ReadAllBytes(staged + ":additional").Single());
        Assert.False(File.Exists(Path.Combine(root.FullName, "output.zip")));
    }

    [Fact]
    public async Task DuplicateAndLockedSourcesCannotProducePartialArchives()
    {
        var source = Create();
        var locked = Create("locked.txt", 17);
        using var pin = File.Open(locked.Path, FileMode.Open, FileAccess.Read, FileShare.None);
        await Assert.ThrowsAsync<IOException>(() =>
            ExplorerFiles.CompressAsync(root.FullName, "duplicate", [source, source]));
        var failure = await Record.ExceptionAsync(() =>
            ExplorerFiles.CompressAsync(root.FullName, "locked", [source, locked]));
        Assert.True(failure is IOException or Win32Exception);
        Assert.Equal(2, root.GetFileSystemInfos().Length);
    }

    [Fact]
    public async Task ArchiveStatusAndFileTimesRoundTrip()
    {
        var file = Create("测试.txt");
        var empty = Create("empty", 0);
        var modified = new DateTime(2020, 5, 4, 12, 10, 8, DateTimeKind.Local);
        File.SetLastWriteTime(file.Path, modified);
        List<ArchiveProgress> states = [];
        var progress = new Reporter(states.Add);
        var zip = await ExplorerFiles.CompressAsync(root.FullName, "output", [file, empty], progress: progress);
        void Check()
        {
            Assert.Contains(states, value => !value.Verifying && value.Bytes > 0);
            Assert.Equal(new ArchiveProgress(true, 2, 512000), states[^1]);
            Assert.Equal(states.OrderBy(x => x.Verifying).ThenBy(x => x.Items).ThenBy(x => x.Bytes), states);
            states.Clear();
        }
        Check();
        var output = await ExplorerFiles.ExtractAsync(zip, "extract", progress: progress);
        Check();
        Assert.Equal(modified, File.GetLastWriteTime(Path.Combine(output, file.Name)));
        Assert.True(File.ReadAllBytes(file.Path).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(output, file.Name))));
        using var read = ZipFile.OpenRead(zip);
        Assert.Equal([file.Name, empty.Name], read.Entries.Select(entry => entry.FullName));
    }
}
