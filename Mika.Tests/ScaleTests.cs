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

    [ScaleFact]
    public async Task MeasureVerifiedArchive()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "archive-in")).FullName;
        byte[] contents = new byte[8 * 1024 * 1024];
        new Random(5632).NextBytes(contents);
        File.WriteAllBytes(Path.Combine(source, "large.bin"), contents);
        for (int i = 0; i < 256; i++)
            File.WriteAllBytes(Path.Combine(source, $"{i}.txt"), contents.AsSpan(i * 4096, 4096));

        for (int round = 0; round <= 5; round++)
        {
            var timer = Stopwatch.StartNew();
            var archive = await ExplorerFiles.CompressAsync(root, $"package-{round}", [new(source, true, "")]);
            var create = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var extracted = await ExplorerFiles.ExtractAsync(archive, $"unpacked-{round}");
            timer.Stop();
            var path = Path.Combine(extracted, "archive-in");
            Assert.Equal(257, Directory.GetFiles(path).Length);
            Assert.True(contents.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(path, "large.bin"))));
            for (int i = 0; i < 256; i++)
                Assert.True(contents.AsSpan(i * 4096, 4096).SequenceEqual(File.ReadAllBytes(Path.Combine(path, $"{i}.txt"))));
            output.WriteLine($"BENCH archive round={round} zip={create:F2} unzip={timer.Elapsed.TotalMilliseconds:F2} bytes={new FileInfo(archive).Length}");
        }
    }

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
    public void MeasureVerifiedSmallFiles()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "small")).FullName;
        var payload = new byte[1024];
        new Random(42).NextBytes(payload);
        const int count = 1000;
        for (int i = 0; i < count; i++) File.WriteAllBytes(Path.Combine(source, $"{i:D4}.bin"), payload);
        for (int round = 0; round < 7; round++)
        {
            var target = Directory.CreateDirectory(Path.Combine(root, $"out-{round}")).FullName;
            var history = Environment.GetEnvironmentVariable("MIKA_HISTORY") == "1"
                ? new PlatformStore(Path.Combine(root, $"history-{round}")) : null;
            var job = new TransferJob(new(source, target, false, Conflict.KeepBoth, true, 0)) { Store = history };
            long before = GC.GetAllocatedBytesForCurrentThread();
            var clock = Stopwatch.StartNew();
            job.Run();
            clock.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Empty(job.Errors);
            Assert.Equal(count, job.Done);
            Assert.Equal(count * payload.Length, job.Bytes);
            if (history != null) Assert.Equal(count, history.List<Operation>("history").Count());
            var files = Directory.GetFiles(Path.Combine(target, "small"));
            Assert.Equal(count, files.Length);
            foreach (var path in files) Assert.True(payload.AsSpan().SequenceEqual(File.ReadAllBytes(path)));
            output.WriteLine($"BENCH small round={round} ms={clock.Elapsed.TotalMilliseconds:F2} alloc={allocated}");
        }
    }

    [ScaleFact]
    public void MeasureProtectedSnapshots()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "protected")).FullName;
        var paths = Enumerable.Range(0, 128).Select(i =>
        {
            var path = Path.Combine(folder, $"{i}.dat");
            var bytes = new byte[4096];
            new Random(i + 34).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            if (i % 8 == 0) File.WriteAllBytes(path + ":note", bytes.AsSpan(0, 1024));
            return path;
        }).ToArray();
        for (int round = 0; round <= 3; round++)
        {
            var store = new PlatformStore(Path.Combine(root, $"vault-{round}"));
            store.Put("protected", folder, folder);
            var versions = new Versions(store);
            var timer = Stopwatch.StartNew();
            versions.ProtectBatch(paths, "test");
            timer.Stop();
            var records = store.List<Operation>("history").Where(op => op.Batch == "test").ToArray();
            Assert.Equal(paths.Length, records.Length);
            foreach (var op in records)
            {
                Assert.Equal(Versions.Hash(op.Path), op.Hash);
                Assert.Equal(op.Target, versions.Verify(op));
                Assert.Equal(TransferJob.NamedStreams(op.Path), TransferJob.NamedStreams(op.Target));
                foreach (var stream in TransferJob.NamedStreams(op.Path))
                    Assert.Equal(File.ReadAllBytes(op.Path + stream), File.ReadAllBytes(op.Target + stream));
            }
            output.WriteLine($"BENCH protect entries=128 streams=16 round={round} ms={timer.Elapsed.TotalMilliseconds:F2}");
        }
    }

    [ScaleFact]
    [Trait("Category", "Scale")]
    public void MeasureDeletionPreparation()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateDirectory(Path.Combine(root, "selected")).FullName;
        var rows = Enumerable.Range(0, 1000).Select(i =>
        {
            string path = Path.Combine(folder, $"item-{i:D4}.bin");
            File.WriteAllBytes(path, []);
            return new Entry(path, false, "", Bytes: 0);
        }).ToArray();
        var paths = rows.Select(r => r.Path).ToArray();
        // Isolate the costs around the Shell call. These fixtures stay in place.
        for (int round = 1; round <= 5; round++)
        {
            var store = new PlatformStore(Path.Combine(root, $"history-{round}"));
            store.SetLimit("history", 10000);
            string batch = PlatformStore.NewId();
            var timer = Stopwatch.StartNew();
            var plan = DeletionPlan.Capture(rows);
            plan.VerifyAll();
            foreach (string path in paths) plan.BeforeDelete(path);
            var checks = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            new Versions(store).ProtectBatch(paths, batch);
            var policy = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            store.LogDeletion(FileAction.Delete, paths, "", batch, "批次返回");
            var history = timer.Elapsed.TotalMilliseconds;
            var records = store.List<Operation>("history").ToArray();
            Assert.Equal(paths.Length, records.Length);
            Assert.Equal(paths, records.Reverse().Select(r => r.Path));
            Assert.All(records, r => Assert.Equal(batch, r.Batch));
            output.WriteLine($"BENCH delete 1000 round={round} verify={checks:F2} policy={policy:F2} history={history:F2} ms");
        }
        Assert.Equal(1000, Directory.GetFiles(folder).Length);
    }

    [ScaleFact]
    [Trait("Category", "Scale")]
    public void MeasureNumberedCopies()
    {
        const int existing = 512;
        var sources = Enumerable.Range(0, 128).Select(i =>
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, $"source-{i}")).FullName, "报告.txt");
            File.WriteAllText(path, $"source {i}");
            return path;
        }).ToArray();
        var clock = new Stopwatch();
        for (int round = 0; round <= 5; round++)
        {
            var target = Directory.CreateDirectory(Path.Combine(root, $"target-{round}")).FullName;
            string FileAt(int n) => Path.Combine(target, n == 1 ? "报告.txt" : $"报告 ({n}).txt");
            for (int n = 1; n <= existing; n++) File.Create(FileAt(n)).Dispose();
            var jobs = sources.Select(path => new TransferJob(new(path, target, false, Conflict.KeepBoth, true, 0))
                { Store = null }).ToArray();
            long before = GC.GetAllocatedBytesForCurrentThread();
            clock.Restart();
            TransferJob.PrepareBatch(jobs);
            foreach (var job in jobs) job.Run();
            clock.Stop();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(existing + sources.Length, Directory.GetFiles(target).Length);
            for (int n = 1; n <= existing; n++) Assert.Equal(0, new FileInfo(FileAt(n)).Length);
            for (int i = 0; i < jobs.Length; i++)
            {
                Assert.Equal(FileAt(existing + 1 + i), jobs[i].ResultPath);
                Assert.Equal($"source {i}", File.ReadAllText(jobs[i].ResultPath!));
            }
            output.WriteLine(FormattableString.Invariant(
                $"BENCH numbered round={round} ms={clock.Elapsed.TotalMilliseconds:F2} bytes={bytes}"));
        }
    }

    [ScaleFact]
    [Trait("Category", "Scale")]
    public async Task MeasureSystemMenu()
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = Enumerable.Range(0, 1000).Select(i => Path.Combine(root, $"项目 {i:D4}.txt")).ToArray();
        foreach (var path in files) File.Create(path).Dispose();

        // Build the real shell menu without displaying it or invoking a verb.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                var clock = new Stopwatch();
                foreach (var selection in new[] { files[..1], files[..100], files })
                for (int round = 0; round <= 5; round++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    clock.Restart();
                    int count = SystemMenu.Build(0, selection, false, false);
                    clock.Stop();
                    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                    Assert.True(count > 0);
                    output.WriteLine(FormattableString.Invariant(
                        $"BENCH menu items={selection.Length} round={round} ms={clock.Elapsed.TotalMilliseconds:F2} bytes={bytes} commands={count}"));
                }
                FileDropTests.AssertMenuSelection(files);
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
        }) { IsBackground = true, Name = "Mika.MenuBenchmark" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromMinutes(3));
    }

    [ScaleFact]
    [Trait("Category", "Scale")]
    public void MeasureGrouping()
    {
        var today = new DateTime(2026, 6, 26);
        string[] extensions = [".txt", ".cs", ".JPG", ".txt", ".zip", ".mika", ".PDF", ".log"];
        var rows = Enumerable.Range(0, 100000)
            .Select(i => new Entry(Path.Combine(root, $"数据{i:D6}" + extensions[i % extensions.Length]),
                false, "", today.AddDays(-(i % 31)), (i % 5) switch
                { 0 => 0, 1 => 1024, 2 => 2L << 20, 3 => 200L << 20, _ => 2L << 30 })).ToArray();
        var clock = new Stopwatch();
        for (int i = 0; i <= 6; i++)
        foreach (var column in new[] { "Date", "Kind", "Size" })
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            clock.Restart();
            var display = Browser.BuildGroups(rows, column, today);
            clock.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(rows.Length, display.Length);
            Assert.Equal(column == "Size" ? 5 : 6, display.Count(e => e.HasGroupLabel));
            Assert.Equal(rows.Length, display.Select(row => row.Path).Distinct().Count());
            output.WriteLine(FormattableString.Invariant($"BENCH group {column} round={i} ms={clock.Elapsed.TotalMilliseconds:F2} bytes={allocated}"));
        }
    }

    void MeasurePreflight(string dir, int expected)
    {
        for (int round = 0; round <= 6; round++)
        {
            if (round % 2 == 0) Run(false, round);
            Run(true, round);
            if (round % 2 != 0) Run(false, round);
        }

        void Run(bool compact, int round)
        {
            var job = new TransferJob(new(dir, root, false, Conflict.KeepBoth, true, 0));
            var source = new DirectoryInfo(dir);
            long before = GC.GetAllocatedBytesForCurrentThread();
            var elapsed = Stopwatch.StartNew();
            long total;
            int count;
            if (compact)
            {
                var plan = job.ScanTree(dir, default);
                total = job.Total;
                count = job.Count;
                if (plan.Count != 1 || plan[0].Files.Count != count) throw new InvalidDataException();
            }
            else
            {
                var entries = TreeScan.Walk(dir, default, ex => throw ex).Prepend(source).ToArray();
                total = entries.OfType<FileInfo>().Sum(f => f.Length);
                count = entries.OfType<FileInfo>().Count();
            }
            elapsed.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(expected, count);
            Assert.Equal(0, total);
            output.WriteLine(FormattableString.Invariant($"BENCH preflight round={round} compact={compact} ms={elapsed.Elapsed.TotalMilliseconds:F2} bytes={allocated}"));
        }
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
        MeasurePreflight(dir, 100000);
        clock.Restart();
        var batch = BatchRename.Capture(browser.Entries[..20000]);
        var preview = batch.Preview("{name}-{n}", "", "");
        Assert.Equal(20000, preview.Count(step => step.Preview.Length > 0));
        output.WriteLine($"BENCH rename preview 20000: {clock.Elapsed.TotalMilliseconds:F2} ms");
        for (int round = 1; round <= 5; round++)
        {
            clock.Restart();
            var revised = batch.Preview("{n}-{name}", "", "");
            Assert.Equal(20000, revised.Length);
            Assert.Equal(preview[^1].FileId, revised[^1].FileId);
            output.WriteLine($"BENCH rename template 20000 round={round}: {clock.Elapsed.TotalMilliseconds:F2} ms");
        }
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
