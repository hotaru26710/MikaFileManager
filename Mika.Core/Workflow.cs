namespace Mika.Core;

public record Workflow(string Name, string Root, string Query, string Action, string Destination, bool Enabled = false)
{
    public record Step(string Path, string Target, string Identity, long Length, long Modified);
    public Step[] Plan(CancellationToken token)
    {
        if (Action is not ("快照" or "复制" or "报告")) throw new InvalidDataException("动作不受支持");
        if (Action == "复制")
        {
            TreeScan.CheckDirectory(Destination);
            if (Versions.Inside(Root, Destination)) throw new IOException("目标不能位于触发范围内");
        }
        var query = new RuleCondition(Query);
        var steps = new List<Step>();
        HashSet<string> targets = new(StringComparer.OrdinalIgnoreCase);
        foreach (var f in TreeScan.Walk(Root, token, ex => throw ex).OfType<FileInfo>())
        {
            if (!query.Matches(new(f.FullName,false,"",f.LastWriteTime,f.Length), f.CreationTime)) continue;
            var target = Action == "复制" ? Path.Combine(Destination,f.Name) : "";
            if (target != "" && (Path.Exists(target) || !targets.Add(target))) throw new IOException("目标冲突 " + target);
            if (steps.Count >= 200) throw new IOException("每次最多 200 项，请缩小范围");
            steps.Add(new(f.FullName,target,FolderUsage.Inspect(f.FullName).Id,f.Length,f.LastWriteTimeUtc.Ticks));
        }
        return steps.ToArray();
    }

    public int Execute(PlatformStore store, Step[] approved, CancellationToken token)
    {
        if (!Enabled) throw new InvalidOperationException("规则已停用");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        token = timeout.Token;
        var steps = Plan(token);
        if (!steps.SequenceEqual(approved)) throw new IOException("预演已失效，请重新检查");
        var batch = PlatformStore.NewId();
        foreach (var step in steps)
        {
            PlatformJob.Checkpoint(token);
            try
            {
                if (Action == "快照") new Versions(store).Save(step.Path,"自动化",token: token);
                if (Action == "复制")
                {
                    var job = new TransferJob(new(step.Path,Destination,false,Conflict.Skip,true,0));
                    using var registration = token.Register(job.Cancellation.Cancel);
                    job.Copy();
                    if (job.Errors.Count > 0 || job.Skipped > 0) throw new IOException("复制失败或冲突 " + string.Join(", ",job.Errors));
                }
                store.Log(Action == "快照" ? "版本保护" : Action,step.Path,step.Target,"自动化","成功",null,batch);
            }
            catch (Exception ex)
            {
                store.Log("规则失败",step.Path,step.Target,"自动化",ex.Message,null,batch);
                throw;
            }
        }
        return steps.Length;
    }
}
