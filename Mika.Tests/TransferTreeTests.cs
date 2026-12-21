using Mika.Core;
using System.Runtime.Versioning;

namespace Mika.Tests;

[SupportedOSPlatform("windows")]
public sealed class TransferTreeTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mika-tree-");

    public void Dispose() => root.Delete(true);

    [Fact]
    public async Task PausedPreparationCanBeCanceledBeforeWriting()
    {
        var input = root.CreateSubdirectory("in");
        var target = root.CreateSubdirectory("out");
        File.WriteAllText(Path.Combine(input.FullName, "item"), "data");
        var job = new TransferJob(new(input.FullName, target.FullName, false, Conflict.KeepBoth, true, 0));
        job.Running.Reset();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = Task.Run(() =>
        {
            started.SetResult();
            return job.ScanTree(input.FullName, job.Cancellation.Token);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(80);
            Assert.False(scan.IsCompleted);
            Assert.Equal(0, job.Count);
        }
        finally { job.Cancellation.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(target.GetFileSystemInfos());
    }

    [Fact]
    public void PreflightIncludesHiddenItemsAndKeepsOnlyNamesWithinEachFolder()
    {
        var input = root.CreateSubdirectory("in");
        var nested = input.CreateSubdirectory("中文");
        var empty = nested.CreateSubdirectory("empty");
        string path = Path.Combine(nested.FullName, "hidden.dat");
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetAttributes(path, FileAttributes.Hidden);
        File.WriteAllBytes(Path.Combine(input.FullName, "root.dat"), [4]);
        var job = new TransferJob(new(input.FullName, root.FullName, false, Conflict.KeepBoth, true, 0));
        var plan = job.ScanTree(input.FullName, default);
        Assert.Equal(3, plan.Count);
        Assert.Equal(2, job.Count);
        Assert.Equal(4, job.Total);
        Assert.Equal("root.dat", Assert.Single(plan[0].Files));
        Assert.Equal("hidden.dat", Assert.Single(plan[1].Files));
        Assert.Same(plan[0], plan[1].Parent);
        Assert.Same(plan[1], plan[2].Parent);
        Assert.Equal(empty.FullName, plan[2].Source);
        Assert.Empty(plan[2].Files);
        Assert.All(plan, step => Assert.Null(step.MoveIds));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "in (2)")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderReplacedAfterPreflightIsNeverTraversed(bool replaceDestination)
    {
        var input = root.CreateSubdirectory("in");
        var target = root.CreateSubdirectory("out");
        var child = input.CreateSubdirectory("child");
        File.WriteAllText(Path.Combine(child.FullName, "kept"), "original");
        File.WriteAllBytes(Path.Combine(input.FullName, "pause.bin"), new byte[1024 * 1024]);
        var job = new TransferJob(new(input.FullName, target.FullName, false, Conflict.KeepBoth, true, 1));
        var work = Task.Run(job.Run);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Interlocked.Read(ref job.Bytes) == 0 && !work.IsCompleted) await Task.Delay(5, timeout.Token);
        var output = Path.Combine(target.FullName, input.Name, child.Name);
        if (replaceDestination)
        {
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "arrival"), "untouched");
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => work);
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(output, "arrival")));
            Assert.Single(Directory.GetFiles(output));
        }
        else
        {
            Directory.Move(child.FullName, child.FullName + ".old");
            Directory.CreateDirectory(child.FullName);
            File.WriteAllText(Path.Combine(child.FullName, "kept"), "replacement");
            await Assert.ThrowsAsync<IOException>(() => work);
            Assert.True(job.RetryBlocked);
            Assert.False(Directory.Exists(output));
            Assert.Equal("replacement", File.ReadAllText(Path.Combine(child.FullName, "kept")));
        }
    }

    [Fact]
    public async Task CrossVolumeMoveDoesNotRemoveAChildReplacedAfterScanning()
    {
        if (Path.GetPathRoot(root.FullName) == Path.GetPathRoot(AppContext.BaseDirectory)) return;
        var input = root.CreateSubdirectory("in");
        var child = input.CreateSubdirectory("child");
        string file = Path.Combine(child.FullName, "file");
        File.WriteAllText(file, "original");
        File.WriteAllBytes(Path.Combine(input.FullName, "pause.bin"), new byte[1024 * 1024]);
        var original = TransferJob.Identity(file);
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(input.FullName, target.FullName, true, Conflict.KeepBoth, true, 1));
            var work = Task.Run(job.Run);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Interlocked.Read(ref job.Bytes) == 0 && !work.IsCompleted) await Task.Delay(5, timeout.Token);
            File.Move(file, file + ".old");
            File.WriteAllText(file, "replacement");
            await work;
            Assert.NotEmpty(job.Errors);
            Assert.False(job.CanRetry);
            Assert.Equal(original, Assert.Single(job.FailedFiles).SourceId);
            Assert.Equal("replacement", File.ReadAllText(file));
            Assert.Equal("original", File.ReadAllText(file + ".old"));
            Assert.False(File.Exists(Path.Combine(target.FullName, input.Name, "child", "file")));
        }
        finally { target.Delete(true); }
    }
}
