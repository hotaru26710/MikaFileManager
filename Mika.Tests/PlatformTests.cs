using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("MikaTest").FullName;
    PlatformStore Store => new(Path.Combine(root, "data"));
    string Sample(string name = "sample.txt", string data = "abc")
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, data);
        return path;
    }
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void TransferLogCommitsImmediatelyAndKeepsProtectedVersions()
    {
        var store = Store;
        store.SetLimit("history", 100);
        store.Log("快照", "protected", "backup", "版本保护", "成功");
        using var history = new PlatformStore.TransferHistory(store);
        history.Record("复制", "first", "one");
        Assert.Equal("one", store.List<Operation>("history").First().Target);
        for (int i = 0; i < 101; i++) history.Record("复制", $"file-{i}", "out");
        var rows = store.List<Operation>("history").ToArray();
        Assert.Equal(101, rows.Length);
        Assert.Equal("file-100", rows[0].Path);
        Assert.Equal("file-1", rows[^2].Path);
        Assert.Equal("protected", rows[^1].Path);
    }

    [Fact]
    public async Task TransferJobsLogConcurrentlyWithoutSharingTransactions()
    {
        var store = Store;
        store.Log("start", "", "", "test", "");
        var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            using var history = new PlatformStore.TransferHistory(store);
            for (int j = 0; j < 20; j++) history.Record("移动", $"{i}/{j}", "out");
        }));
        await Task.WhenAll(tasks);
        var records = store.List<Operation>("history").Where(o => o.Action == "移动").ToArray();
        Assert.Equal(80, records.Length);
        Assert.Equal(80, records.Select(o => o.Path).Distinct().Count());
    }

    [Fact]
    public void AFailedHistoryOpenReleasesTheDatabaseWithoutReplacingIt()
    {
        var store = Store;
        Directory.CreateDirectory(store.Root);
        string database = Path.Combine(store.Root, "platform.db");
        var content = new string('x', 4096);
        File.WriteAllText(database, content);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => new PlatformStore.TransferHistory(store));
        using var exclusive = File.Open(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var reader = new StreamReader(exclusive);
        Assert.Equal(content, reader.ReadToEnd());
    }

    [Fact]
    public async Task QueueWorkersCanShareHistoryWithoutMixingRecords()
    {
        var store = Store;
        using var history = new PlatformStore.TransferHistory(store);
        var target = Directory.CreateDirectory(Path.Combine(root, "dest")).FullName;
        var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            for (int j = 0; j < 20; j++)
            {
                string name = $"{i}-{j}.txt";
                string path = Sample(name, name);
                var job = new TransferJob(new(path, target, i % 2 == 1, Conflict.Skip, true, 0)) { Store = store };
                job.Run(history);
                Assert.Empty(job.Errors);
                Assert.Equal(1, job.Done);
                Assert.Equal(name, File.ReadAllText(job.ResultPath!));
            }
        }));
        await Task.WhenAll(tasks);
        var rows = store.List<Operation>("history").ToArray();
        Assert.Equal(80, rows.Length);
        Assert.Equal(80, rows.Select(row => row.Target).Distinct().Count());
        Assert.All(rows, row =>
        {
            Assert.Equal(Path.GetFileName(row.Path), File.ReadAllText(row.Target));
            Assert.Equal(File.Exists(row.Path) ? "复制" : "移动", row.Action);
        });
        string other = Sample("other.txt");
        var mismatch = new TransferJob(new(other, target, true, Conflict.Skip, true, 0)) { Store = new(root) };
        Assert.Throws<ArgumentException>(() => mismatch.Run(history));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task JournalAndTasks()
    {
        Store.Log("copy", "a", "b", "local", "ok");
        Assert.Equal("a", Store.List<Operation>("history").Single().Path);
        Assert.Equal(3, await Store.Run("test", _ => 3, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.Run("test", _ => 1, new(true)));
        Assert.Equal(2, Store.List<string>("jobs").Count());
    }
}
