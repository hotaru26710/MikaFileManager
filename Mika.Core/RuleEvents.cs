namespace Mika.Core;

public record WatchRule(Workflow Rule,string Trigger);

public sealed partial class RuleScheduler
{
    readonly Dictionary<string,FileSystemWatcher> watchers = [];
    readonly Dictionary<(string Rule,string Path),CancellationTokenSource> pending = [];
    readonly Queue<DateTime> executions = new();
    volatile WatchRule[] transferRules = [];
    public bool HasTransferEvents => transferRules.Length > 0;
    public static readonly string[] Events = ["创建或移入","修改","删除","重命名","传输完成","软件启动"];

    public void Watch(WatchRule watch)
    {
        lock (gate)
        {
            Attach(watch,false);
            store.Put("events",watch.Rule.Name,watch);
            RememberTransferRule(watch);
        }
    }

    void Attach(WatchRule watch,bool startup)
    {
        var rule = watch.Rule;
        var root = LocalFiles.Scope(rule.Root);
        if (!Events.Contains(watch.Trigger) || !rule.Enabled || rule.Action is not ("报告" or "快照") ||
            watch.Trigger == "删除" && rule.Action != "报告" || Versions.Inside(root,store.Root) ||
            Versions.Inside(store.Root,root) || string.IsNullOrWhiteSpace(rule.Name))
            throw new IOException("事件仅允许本地独立目录的快照和报告，删除只允许报告");
        _ = new RuleCondition(rule.Query);
        if (watchers.Remove(rule.Name,out var previous)) previous.Dispose();
        if (watch.Trigger == "软件启动")
        {
            if (startup) Enqueue(watch,root);
            return;
        }
        if (watch.Trigger == "传输完成") return;
        var watcher = new FileSystemWatcher(root) { IncludeSubdirectories=true,
            NotifyFilter=NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
        void Queue(object sender,FileSystemEventArgs e)
        {
            lock (gate)
                if (watchers.GetValueOrDefault(rule.Name) == sender) Enqueue(watch,e.FullPath);
        }
        if (watch.Trigger == "创建或移入") watcher.Created += Queue;
        if (watch.Trigger == "修改") watcher.Changed += Queue;
        if (watch.Trigger == "删除") watcher.Deleted += Queue;
        if (watch.Trigger == "重命名") watcher.Renamed += Queue;
        watcher.Error += (_,e) => System.Diagnostics.Trace.TraceError(e.GetException().ToString());
        watchers[rule.Name] = watcher;
        watcher.EnableRaisingEvents = true;
    }

    // Cache only event routing. Enqueue checks both persisted grants again before executing.
    void RememberTransferRule(WatchRule watch)
    {
        var remaining = transferRules.Where(item => item.Rule.Name != watch.Rule.Name);
        transferRules = watch.Trigger == "传输完成" ? remaining.Append(watch).ToArray() : remaining.ToArray();
    }

    public void TransferComplete(TransferSpec transfer)
    {
        lock (gate)
            foreach (var watch in transferRules)
                if (Versions.Inside(watch.Rule.Root,transfer.Destination)) Enqueue(watch,transfer.Destination);
    }

    void Enqueue(WatchRule watch,string path)
    {
        var key = (watch.Rule.Name,path);
        if (pending.TryGetValue(key,out var old)) old.Cancel();
        if (pending.Count >= 200) { System.Diagnostics.Trace.TraceWarning("事件队列已满"); return; }
        var source = pending[key] = new();
        var token = source.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600,token);
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    var now = DateTime.UtcNow;
                    while (executions.TryPeek(out var first) && now-first > TimeSpan.FromMinutes(1)) executions.Dequeue();
                    if (executions.Count >= 60) throw new IOException("每分钟最多 60 次事件");
                    executions.Enqueue(now);
                }
                await store.Run("事件 " + watch.Rule.Name,ct =>
                {
                    var rule = watch.Rule;
                    if (!store.List<WatchRule>("events").Contains(watch) || !store.List<Workflow>("rules").Contains(rule))
                        throw new IOException("事件授权已变化");
                    if (watch.Trigger is "软件启动" or "传输完成") return rule.Execute(store,rule.Plan(ct),ct);
                    if (!Versions.Inside(rule.Root,path)) throw new IOException("路径超出授权目录");
                    TreeScan.CheckDirectory(Path.GetDirectoryName(path)!);
                    bool deleted = watch.Trigger == "删除";
                    var info = new FileInfo(path);
                    if (!deleted && (!info.Exists || TreeScan.Unsafe(info))) return 0;
                    var entry = deleted ? new Entry(path,false,"") : new Entry(path,false,"",info.LastWriteTime,info.Length);
                    if (!new RuleCondition(rule.Query).Matches(entry,deleted ? DateTime.MinValue : info.CreationTime)) return 0;
                    ct.ThrowIfCancellationRequested();
                    if (rule.Action == "快照") new Versions(store).Save(path,"自动化",token: ct);
                    store.Log(watch.Trigger,path,rule.Name,"自动化","匹配");
                    return 1;
                },token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
            finally
            {
                lock (gate) if (pending.GetValueOrDefault(key) == source) pending.Remove(key);
                source.Dispose();
            }
        });
    }
}
