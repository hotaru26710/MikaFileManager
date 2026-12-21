using Mika.Core;

namespace Mika.Tests;

// The desktop app supplies a process-wide store. Keep this fixture isolated
// from tests of the standalone Shell entry points.
[CollectionDefinition("Protected deletion", DisableParallelization = true)]
public sealed class ProtectedDeletionCollection;

[Collection("Protected deletion")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ProtectedDeletionTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MikaProtected-");
    readonly PlatformStore? previous = PlatformStore.Current;
    readonly PlatformStore store;
    readonly Entry item;

    public ProtectedDeletionTests()
    {
        store = new PlatformStore(root.CreateSubdirectory("history").FullName);
        string folder = root.CreateSubdirectory("docs").FullName;
        store.Put("protected", folder, folder);
        item = new(Path.Combine(folder, "one.txt"), false, "");
        File.WriteAllText(item.Path, "one");
        File.WriteAllText(item.Path + ":note", "secret");
        PlatformStore.Current = store;
    }

    public void Dispose()
    {
        PlatformStore.Current = previous;
        root.Delete(true);
    }

    sealed class Backup(Action<int> report) : IProgress<(int Completed, int Total)>
    {
        public void Report((int Completed, int Total) value) => report(value.Completed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task StopBeforeCommitNeverCallsShell(int stopAt)
    {
        using var stop = new CancellationTokenSource();
        var plan = DeletionPlan.Capture([item]);
        bool committing = false;
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ShellFiles.DeleteAsync(plan, 0, preparation: stop.Token,
                backup: new Backup(done => { if (done == stopAt) stop.Cancel(); }), committing: () => committing = true));
        Assert.Equal(stop.Token, canceled.CancellationToken);
        Assert.False(committing);
        Assert.Equal(0, plan.Completed);
        Assert.Equal("one", File.ReadAllText(item.Path));
        Assert.Equal("secret", File.ReadAllText(item.Path + ":note"));
        var records = store.List<Operation>("history").ToArray();
        Assert.Equal(stopAt, records.Length);
        Assert.All(records, op => Assert.Equal("快照", op.Action));
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("missing")]
    [InlineData("source")]
    [InlineData("replaced")]
    public async Task MissingOrChangedProtectedDataPreventsDeletion(string change)
    {
        var plan = DeletionPlan.Capture([item], permanent: true);
        bool changed = false;
        void Change()
        {
            string blob = store.List<Operation>("history").Single().Target;
            if (change == "stream") File.WriteAllText(blob + ":note", "edited");
            if (change == "missing") File.Delete(blob);
            if (change == "source") File.WriteAllText(item.Path + ":note", "edited");
            if (change == "replaced")
            {
                File.Move(blob, blob + ".prior");
                File.Copy(item.Path, blob);
            }
            changed = true;
        }
        await Assert.ThrowsAsync<IOException>(() => ShellFiles.DeleteAsync(plan, 0, committing: Change));
        Assert.True(changed);
        Assert.Equal(0, plan.Completed);
        Assert.Equal("one", File.ReadAllText(item.Path));
        Assert.Equal(change == "source" ? "edited" : "secret", File.ReadAllText(item.Path + ":note"));
    }

    [Fact]
    public async Task ProtectedRecycleAndRestoreKeepAllStreams()
    {
        var plan = DeletionPlan.Capture([item]);
        try
        {
            await ShellFiles.DeleteAsync(plan, 0);
            Assert.False(File.Exists(item.Path));
            Assert.Equal(1, plan.Completed);
            var saved = store.List<Operation>("history").Single(op => op.Action == "快照");
            var versions = new Versions(store);
            var restore = versions.PlanDeleted(saved.Batch!, default);
            Assert.Equal(saved, Assert.Single(restore));
            var copy = item.Path + ".copy";
            versions.Restore(saved, copy);
            Assert.Equal("one", File.ReadAllText(copy));
            Assert.Equal("secret", File.ReadAllText(copy + ":note"));
        }
        finally
        {
            var rows = (await ShellFiles.ReadBinAsync()).Where(row => row.OriginalPath == item.Path).ToArray();
            if (rows.Length > 0) await ShellFiles.RestoreAsync(rows, null);
        }
        Assert.Equal("secret", File.ReadAllText(item.Path + ":note"));
    }
}
