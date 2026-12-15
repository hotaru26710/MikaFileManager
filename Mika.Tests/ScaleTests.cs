using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Mika.Core;
using Xunit.Abstractions;

namespace Mika.Tests;

public sealed class ScaleFactAttribute : FactAttribute
{
    public ScaleFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MIKA_SCALE") != "1") Skip = "Set MIKA_SCALE=1 to run";
    }
}

public sealed class ScaleTests(ITestOutputHelper output) : IDisposable
{
    readonly string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Fixtures",
        Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(root, true);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLinkW(string link, string source, nint security);

    [Fact]
    public void HardLinksAndLockedFiles()
    {
        var original = Path.Combine(root, "data");
        File.WriteAllBytes(original, [1, 2, 3]);
        Assert.True(CreateHardLinkW(Path.Combine(root, "alias"), original, 0));
        Assert.Equal(new FolderUsage(3, 2, 0, 0), FolderUsage.Read(root, false, default));
        using var busy = File.Open(original, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(2, FolderUsage.Read(root, false, default).Skipped);
    }

    [Fact]
    public void LongUnicodePathsAndCancelledUpdate()
    {
        string path = root;
        for (int i = 0; i < 40; i++) path = Path.Combine(path, "目录-测试-" + i);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "目标.txt"), "ok");
        using var catalog = new Catalog(Path.Combine(root, "test.db"), root, []);
        Assert.Throws<OperationCanceledException>(() => catalog.Update(new(true)));
        catalog.Update(default);
        Assert.Single(catalog.Find((e, _) => e.Name == "目标.txt", default));
    }

    [Fact]
    public async Task InterruptedCopyLeavesOriginal()
    {
        var source = Path.Combine(root, "source");
        var target = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        using (var stream = File.Create(source)) stream.SetLength(4 * 1024 * 1024);
        var job = new TransferJob(new(source, target, false, Conflict.KeepBoth, true, 1));
        job.Cancellation.CancelAfter(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(job.Copy));
        Assert.Equal(4 * 1024 * 1024, new FileInfo(source).Length);
        Assert.False(File.Exists(Path.Combine(target, "source")));
    }

    [ScaleFact]
    [Trait("Category", "Scale")]
    public async Task MeasureDirectoryAndIndex()
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "rows")).FullName;
        var browser = new Browser(new());
        var clock = Stopwatch.StartNew();
        int generated = 0;
        foreach (int count in new[] { 100, 10000, 100000 })
        {
            for (; generated < count; generated++) File.Create(Path.Combine(dir, $"数据{generated:D6}.txt")).Dispose();
            clock.Restart();
            await browser.Navigate(dir);
            clock.Stop();
            Assert.Equal(count, browser.Entries.Length);
            output.WriteLine($"BENCH navigate {count}: {clock.Elapsed.TotalMilliseconds:F2} ms");
        }
        for (int i = 0; i < 6; i++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            clock.Restart();
            var page = LocalFiles.Search(dir, static _ => true, default, true, "missing", static _ => { });
            clock.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.Empty(page.Items);
            output.WriteLine($"BENCH scan 100000: {clock.Elapsed.TotalMilliseconds:F2} ms, {allocated} bytes");
        }
        clock.Restart();
        var preview = BatchRename.Plan(browser.Entries[..20000], "{name}-{n}", "", "");
        Assert.Equal(20000, preview.Count(step => step.Preview.Length > 0));
        output.WriteLine($"BENCH rename preview 20000: {clock.Elapsed.TotalMilliseconds:F2} ms");
        var path = Path.Combine(root, "million.db");
        using var cat = new Catalog(path, dir, []);
        clock.Restart();
        cat.Update(default);
        output.WriteLine($"BENCH catalog 100000: {clock.Elapsed.TotalMilliseconds:F2} ms");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE mock(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM mock WHERE i<900000)
            INSERT INTO items SELECT 'mock/'||i,'simulated-'||i,0,100,0,0 FROM mock;
            SELECT count(*) FROM items;
            """;
        Assert.Equal(1000000L, cmd.ExecuteScalar());
        foreach (var term in new[] { "000001.txt", "099999.txt", "missing", "missing" })
        {
            var q = new NameQuery(term);
            clock.Restart();
            var result = cat.Find(q.Matches, default, q.Literal).FirstOrDefault();
            clock.Stop();
            Assert.Equal(term == "missing", result == null);
            output.WriteLine($"BENCH 1M {term}: {clock.Elapsed.TotalMilliseconds:F2} ms");
        }
        var source = Path.Combine(root, "block.bin");
        using (var file = File.Create(source)) file.SetLength(64 * 1024 * 1024);
        var target = Directory.CreateDirectory(Path.Combine(root, "output")).FullName;
        var job = new TransferJob(new(source, target, false, Conflict.KeepBoth, true, 0));
        clock.Restart();
        job.Copy();
        clock.Stop();
        Assert.Empty(job.Errors);
        Assert.Equal(1, job.Done);
        output.WriteLine($"BENCH 64 MiB SHA256: {clock.Elapsed.TotalMilliseconds:F2} ms");
    }
}
