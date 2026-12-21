using Mika.Core;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mika.Tests;

[SupportedOSPlatform("windows")]
public sealed class CopyUndoTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mika-undo-");
    string Output => root.CreateSubdirectory("out").FullName;
    public void Dispose() => root.Delete(true);

    TransferJob Copy(string name, Conflict policy = Conflict.KeepBoth, bool verify = true)
    {
        var source = Path.Combine(root.FullName, name);
        if (!File.Exists(source)) File.WriteAllText(source, "initial");
        var job = new TransferJob(new(source, Output, false, policy, verify, 0)) { Store = null };
        job.Copy();
        Assert.Empty(job.Errors);
        job.State = job.Skipped == 0 ? "完成" : "含跳过";
        return job;
    }

    sealed class Report(Action<int> onProgress) : IProgress<int>
    {
        void IProgress<int>.Report(int value) => onProgress(value);
    }

    [Fact]
    public async Task InterruptedCopyUndoCanRestoreOnlyTheRecycledSubset()
    {
        var jobs = new[] { Copy("one.txt"), Copy("two.txt") };
        var edit = PathEdit.CompletedCopies(jobs)!;
        var paths = edit.CopyTargets;
        var originalIds = paths.ToDictionary(path => path, TransferJob.Identity);
        string? changed = null;
        var progress = new Report(count =>
        {
            if (count != 1) return;
            changed = paths.Single(File.Exists);
            File.Move(changed, changed + ".moved");
            File.WriteAllText(changed, "new");
        });
        try
        {
            var error = await Assert.ThrowsAsync<PartialCopyUndoException>(() => edit.UndoCopyAsync(0, progress));
            Assert.NotNull(changed);
            Assert.Equal(changed, Assert.Single(error.Remaining.CopyTargets));
            var removed = Assert.Single(error.Removed.CopyTargets);
            Assert.NotEqual(changed, removed);
            var restore = error.Removed.MatchRecycled(await ShellFiles.ReadBinAsync());
            await ShellFiles.RestoreAsync(restore, null);
            var restored = Assert.IsType<PathEdit>(error.Removed.RestoredCopies());
            Assert.Equal(removed, Assert.Single(restored.CopyTargets));
            Assert.Equal(originalIds[removed], TransferJob.Identity(removed));
            Assert.Equal(originalIds[changed], TransferJob.Identity(changed + ".moved"));
            Assert.Equal("new", File.ReadAllText(changed));
            await Assert.ThrowsAsync<IOException>(() => error.Remaining.UndoCopyAsync(0));
            Assert.Equal("new", File.ReadAllText(changed));
        }
        finally
        {
            var remaining = (await ShellFiles.ReadBinAsync()).Where(row => paths.Contains(row.OriginalPath)).ToArray();
            if (remaining.Length > 0) await ShellFiles.RestoreAsync(remaining, Output);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingVerificationLeavesEveryCopyAndReleasesHandles(bool atEnd)
    {
        File.WriteAllBytes(Path.Combine(root.FullName, "large.bin"), new byte[3 * 1024 * 1024]);
        var first = Copy("large.bin");
        var last = Copy("last.txt");
        var edit = PathEdit.CompletedCopies([first, last])!;
        using var stop = new CancellationTokenSource();
        List<int> reports = [];
        var verification = new Report(percent =>
        {
            reports.Add(percent);
            if (!atEnd || percent == 100) stop.Cancel();
        });
        bool recycling = false;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            edit.UndoCopyAsync(0, null, verification, stop.Token, () => recycling = true));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.False(recycling);
        Assert.InRange(reports[0], 1, 99);
        Assert.True(reports.SequenceEqual(reports.Distinct().Order()));
        Assert.Equal(atEnd, reports.Contains(100));
        foreach (var job in new[] { first, last })
        {
            Assert.Equal(File.ReadAllBytes(job.Spec.Source), File.ReadAllBytes(job.ResultPath!));
            using var unlocked = File.Open(job.ResultPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        using var guard = new PathEdit.CopyGuard(edit);
    }

    [Fact]
    public async Task AFailedLastHistoryCheckCannotRecycleAnything()
    {
        var job = Copy("same.txt");
        var edit = PathEdit.CompletedCopies([job])!;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            edit.UndoCopyAsync(0, null, null, default, () => throw new InvalidOperationException("changed")));
        Assert.Equal("initial", File.ReadAllText(job.ResultPath!));
        using var unlocked = File.Open(job.ResultPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task UndoReturnsOnlyTheNumberedCopyToTheBinAndRedoRestoresTheSameItem()
    {
        string original = Path.Combine(Output, "档案.txt");
        File.WriteAllText(original, "existing");
        var job = Copy("档案.txt");
        string copy = Path.Combine(Output, "档案 (2).txt");
        Assert.Equal(copy, job.ResultPath);
        var id = TransferJob.Identity(copy);
        var edit = PathEdit.CompletedCopies([job])!;
        Assert.True(edit.IsCopy);
        File.WriteAllText(job.Spec.Source, "changed source");
        try
        {
            await edit.UndoCopyAsync(0);
            Assert.False(File.Exists(copy));
            Assert.Equal("existing", File.ReadAllText(original));
            Assert.Equal("changed source", File.ReadAllText(job.Spec.Source));
            var bin = await ShellFiles.ReadBinAsync();
            var rows = edit.MatchRecycled(bin);
            File.WriteAllText(copy, "arrival");
            Assert.Throws<IOException>(() => edit.MatchRecycled(bin));
            File.Delete(copy);
            await ShellFiles.RestoreAsync(rows, null);
            Assert.Equal(id, TransferJob.Identity(copy));
            Assert.Equal("initial", File.ReadAllText(copy));
            using var check = new PathEdit.CopyGuard(edit.RestoredCopies()!);
            check.BeforeDelete(copy);
        }
        finally
        {
            if (!File.Exists(copy) && edit.IsCopy)
                await ShellFiles.RestoreAsync(edit.MatchRecycled(await ShellFiles.ReadBinAsync()), null);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool CreateHardLinkW(string link, string source, nint security);

    [Theory]
    [InlineData("edit")]
    [InlineData("replacement")]
    [InlineData("stream")]
    [InlineData("link")]
    [InlineData("parent")]
    public async Task AChangedCopyStopsTheWholeBatchBeforeAnyRecycling(string change)
    {
        var first = Copy("first.txt");
        var last = Copy("last.txt");
        var path = last.ResultPath!;
        var edit = PathEdit.CompletedCopies([first, last])!;
        switch (change)
        {
            case "edit":
                var time = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, "altered");
                File.SetLastWriteTimeUtc(path, time);
                break;
            case "replacement":
                File.Move(path, path + ".old");
                File.WriteAllText(path, "initial");
                break;
            case "stream": File.WriteAllText(path + ":extra", "new data"); break;
            case "link": Assert.True(CreateHardLinkW(path + ".alias", path, 0)); break;
            case "parent":
                var destination = Output;
                Directory.Move(destination, destination + ".old");
                Directory.CreateDirectory(destination);
                File.Move(first.ResultPath!.Replace(destination, destination + ".old"), first.ResultPath!);
                File.Move(path.Replace(destination, destination + ".old"), path);
                break;
        }
        await Assert.ThrowsAsync<IOException>(() => edit.UndoCopyAsync(0));
        Assert.Equal("initial", File.ReadAllText(first.ResultPath!));
        Assert.Equal(change == "edit" ? "altered" : "initial", File.ReadAllText(path));
    }

    [Fact]
    public void AReplacementAfterPreflightIsRejectedAtTheShellCallback()
    {
        var job = Copy("changed.txt");
        var path = job.ResultPath!;
        using var check = new PathEdit.CopyGuard(PathEdit.CompletedCopies([job])!);
        check.BeforeDelete(path);
        File.Move(path, path + ".old");
        File.WriteAllText(path, "different file");
        var guard = new DeleteGuard(true, check: _ => check.BeforeDelete(path));
        Assert.True(guard.PreDeleteItem(0x80, 0) < 0);
        Assert.IsType<IOException>(guard.Rejection);
        Assert.Equal("different file", File.ReadAllText(path));
        Assert.Equal("initial", File.ReadAllText(path + ".old"));
    }

    [Fact]
    public void AValidIdentityWithTheWrongDigestStillStopsUndo()
    {
        var job = Copy("digest.txt");
        var edit = PathEdit.CompletedCopies([job])!;
        job.Receipt!.Digest[0] ^= 1;
        Assert.Throws<IOException>(() => new PathEdit.CopyGuard(edit));
        Assert.Equal("initial", File.ReadAllText(job.ResultPath!));
    }

    [Fact]
    public void AFileWithAnAlternateStreamDoesNotOfferUndo()
    {
        var source = Path.Combine(root.FullName, "extra.txt");
        File.WriteAllText(source, "data");
        File.WriteAllText(source + ":note", "notes");
        var job = Copy("extra.txt");
        Assert.Equal("notes", File.ReadAllText(source + ":note"));
        Assert.Equal("notes", File.ReadAllText(job.ResultPath! + ":note"));
        Assert.Null(PathEdit.CompletedCopies([job]));
    }

    [Fact]
    public void ReceiptIsRequiredForEveryPublishedItem()
    {
        var tracked = Copy("tracked");
        var unverified = Copy("unverified", verify: false);
        Assert.Null(PathEdit.CompletedCopies([tracked, unverified]));
        var replaced = Copy("unverified", Conflict.Replace);
        Assert.Null(PathEdit.CompletedCopies([replaced]));
        var skipped = Copy("tracked", Conflict.Skip);
        Assert.Single(PathEdit.CompletedCopies([skipped, tracked])!.CopyTargets);
        Assert.Null(PathEdit.CompletedCopies([skipped]));
    }
}
