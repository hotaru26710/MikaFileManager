namespace Mika.Core;

public record Schedule(string Id, string Root, int Minutes, DateTimeOffset Next, Workflow? Rule);
public sealed partial class RuleScheduler(PlatformStore store)
{
    readonly object gate = new();
    CancellationTokenSource? lifetime;
    public void Stop(bool clear = false)
    {
        lock (gate)
        {
            lifetime?.Cancel();
            lifetime = null;
            foreach (var watcher in watchers.Values) watcher.Dispose();
            watchers.Clear();
            transferRules = [];
            foreach (var source in pending.Values) source.Cancel();
            if (clear)
                foreach (var item in store.List<WatchRule>("events").ToArray())
                    store.Put<WatchRule?>("events",item.Rule.Name,null);
            if (clear)
                foreach (var item in store.List<Schedule>("schedules").ToArray())
                    store.Put<Schedule?>("schedules",item.Id,null);
        }
    }

    public void Set(Schedule item)
    {
        LocalFiles.Scope(item.Root,true);
        if (Versions.Inside(item.Root,store.Root) && item.Rule != null || Versions.Inside(store.Root,item.Root) ||
            item.Minutes is < 5 or > 525600 || item.Rule != null &&
            (!item.Rule.Enabled || item.Rule.Action is not ("报告" or "快照") || item.Root != item.Rule.Root))
            throw new IOException("仅允许本地目录统计、报告或快照。间隔至少五分钟，规则不可包含平台库。");
        lock (gate)
        {
            store.Put("schedules",item.Id,item);
            Start(false);
        }
    }

    public void Start(bool startup = true)
    {
        lock (gate)
        {
            if (startup)
            {
                var transfers = new List<WatchRule>();
                foreach (var watch in store.List<WatchRule>("events").ToArray())
                    try
                    {
                        Attach(watch,true);
                        if (watch.Trigger == "传输完成") transfers.Add(watch);
                    }
                    catch (Exception e) { store.Log("监听失败",watch.Rule.Root,"","自动化",e.Message); }
                transferRules = transfers.ToArray();
            }
            if (lifetime != null || !store.List<Schedule>("schedules").Any()) return;
            lifetime = new();
            var token = lifetime.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
                    do { await Tick(DateTimeOffset.UtcNow,token); }
                    while (await timer.WaitForNextTickAsync(token));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceError(ex.ToString());
                    lock (gate) if (!token.IsCancellationRequested) lifetime = null;
                }
            },token);
        }
    }

    internal async Task Tick(DateTimeOffset now, CancellationToken token)
    {
        foreach (var item in store.List<Schedule>("schedules").Where(s => s.Next <= now).ToArray())
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!store.List<Schedule>("schedules").Contains(item)) continue;
                store.Put("schedules",item.Id,item with { Next=now.AddMinutes(item.Minutes) });
            }
            try
            {
                await store.Run("定时 " + item.Id,ct =>
                {
                    LocalFiles.Scope(item.Root,true);
                    if (item.Rule == null) return DiskReport.Scan(store,item.Root,ct).Files.Length;
                    if (item.Rule.Action is not ("快照" or "报告") || item.Rule.Root != item.Root ||
                        !store.List<Workflow>("rules").Contains(item.Rule)) throw new IOException("规则已变化，请重新授权定时计划");
                    return item.Rule.Execute(store,item.Rule.Plan(ct),ct);
                },token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            { store.Log("定时任务",item.Root,"","自动化",ex.Message); }
        }
    }
}
