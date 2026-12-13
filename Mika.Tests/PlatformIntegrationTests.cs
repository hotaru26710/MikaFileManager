using Mika.Core;
using System.Diagnostics;
using Xunit.Abstractions;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public async Task QueueCanPauseAndPrioritize()
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<int> order = [];
        var a = Store.Run("pause-test",ct =>
        {
            entered.TrySetResult();
            if (!gate.Wait(5000,ct)) throw new TimeoutException();
            PlatformJob.Checkpoint(ct);
            order.Add(1);
            return true;
        },default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var first = PlatformJob.All.Single(j => j.Name=="pause-test");
        try
        {
            first.Pause(true);
            gate.Set();
            var b = Store.Run("second",_ => { order.Add(2); return true; },default);
            var c = Store.Run("priority-test",_ => { order.Add(3); return true; },default);
            PlatformJob.All.Single(j => j.Name=="priority-test").Prioritize();
            Assert.Empty(order);
            first.Pause(false);
            await Task.WhenAll(a,b,c);
            Assert.Equal(new[]{1,3,2},order);
        }
        finally { first.Pause(false); gate.Set(); }
    }

    [Fact]
    public void LogLimitPreservesSnapshots()
    {
        Store.SetLimit("history",100);
        new Versions(Store).Save(Sample());
        for (int i=0;i<105;i++) Store.Log("test",root,"","test","ok");
        Assert.Equal(101,Store.List<Operation>("history").Count());
        Assert.Equal("快照",Store.List<Operation>("history").Last().Action);
    }

    [Fact]
    public async Task QueueSerializesAndKeepsHistory()
    {
        int busy = 0;
        var store = Store;
        var tasks = Enumerable.Range(0,8).Select(i => store.Run("并发 " + i,_ =>
        {
            Assert.Equal(1,Interlocked.Increment(ref busy));
            try { store.Log("检查",root,"","测试","成功"); }
            finally { Interlocked.Decrement(ref busy); }
            return i;
        },default)).ToArray();
        Assert.Equal(Enumerable.Range(0,8),await Task.WhenAll(tasks));
        Assert.Equal(8,Store.List<Operation>("history").Count());
        Assert.All(Store.List<string>("jobs"),s => Assert.EndsWith("完成",s));
    }

    [Fact]
    public void PreviousHistoryWithoutIdentityCannotReverse()
    {
        var path = Sample();
        var old = new { Time = DateTimeOffset.Now, Action="Rename", Path=path+"1", Target=path,
            Source="Shell", Result="ok", Hash=Versions.Hash(path), Batch="test" };
        Store.Put("history","legacy",old);
        var item = Store.List<Operation>("history").Single();
        Assert.Null(item.Identity);
        Assert.Throws<IOException>(() => new Versions(Store).Reverse(item));
        Assert.True(File.Exists(path));
    }
}

public class PlatformBenchmarks(ITestOutputHelper output)
{
    [ScaleFact]
    public void DiskAndBackup()
    {
        var root = Directory.CreateTempSubdirectory("MikaBench");
        try
        {
            var store = new PlatformStore(Path.Combine(root.FullName,"data"));
            for (int i=0; i<1000; i++)
                File.WriteAllText(Path.Combine(root.FullName,i+".txt"),(i%500).ToString("D4"));
            var sw = Stopwatch.StartNew();
            var scan = DiskReport.Scan(store,root.FullName,default);
            output.WriteLine($"BENCH disk 1000 {sw.ElapsedMilliseconds} ms");
            sw.Restart();
            var count = scan.Duplicates(default).Count();
            output.WriteLine($"BENCH duplicates {count} groups {sw.ElapsedMilliseconds} ms");
            Assert.Equal(500,count);
            var file = Path.Combine(root.FullName,"large.bin");
            using (var stream = File.Create(file)) stream.SetLength(16777216);
            sw.Restart();
            new Versions(store).Save(file);
            output.WriteLine($"BENCH snapshot 16 MiB {sw.ElapsedMilliseconds} ms");
        }
        finally { root.Delete(true); }
    }
}
