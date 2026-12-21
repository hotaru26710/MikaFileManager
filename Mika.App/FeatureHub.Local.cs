using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

internal sealed partial class FeatureHub
{
    Entry[]? results;
    string? navigate;
    void Results(Entry[] items)
    {
        results = items;
    }

    void History()
    {
        var vault = new Versions(store);
        var policy = vault.Policy;
        var capacity = Input("版本容量 MiB",policy.CapacityMiB.ToString());
        var days = Input("保留天数 · 0 不清理，启用后下次快照永久清理过期副本",policy.RetentionDays.ToString());
        ButtonFor("保存版本策略",_ =>
        {
            vault.Configure(new(int.Parse(capacity.Text),int.Parse(days.Text)));
            return Task.CompletedTask;
        });
        var filter = Input("路径、扩展名、来源、操作或日期",selection.FirstOrDefault()?.Path ?? "");
        var dest = Input("恢复到完整文件路径 · 留空使用原路径");
        ButtonFor("刷新时间线",_ => { Refresh(); return Task.CompletedTask; });
        if (selection.Any(e => !e.Folder))
            ButtonFor("保存选中文件快照",async token =>
            {
                await store.Run("快照",ct =>
                {
                    foreach (var file in selection.Where(e => !e.Folder)) { ct.ThrowIfCancellationRequested(); vault.Save(file.Path, token: ct); }
                    return true;
                },token);
                Refresh();
            });
        var active = store.List<string>("protected").Contains(Root);
        fields.Children.Add(Label(UiText.T("删除或覆盖前保存文件及其备用数据流。受保护目录不能整目录删除。")));
        ButtonFor((active ? "解除保护 · " : "启用保护 · ") + Root,_ =>
        {
            active = !active;
            store.Put<string?>("protected",Root,active ? Root : null);
            Line(active ? "已开启保护" : "已解除保护");
            return Task.CompletedTask;
        });
        void Refresh()
        {
            rows.Children.Clear();
            Dictionary<string,Operation> latest = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> batches = [];
            foreach (var op in store.List<Operation>("history").Where(o =>
                $"{o.Time.LocalDateTime:yyyy-MM-dd} {o.Path} {o.Target} {o.Source} {o.Action}".Contains(filter.Text,StringComparison.OrdinalIgnoreCase)).Take(60))
            {
                Line($"{op.Time.LocalDateTime:g} · {op.Source} · {op.Action} · {op.Result}\n{op.Path} → {op.Target}");
                if (op.Action == "快照" && op.Hash != null)
                {
                    if (!File.Exists(op.Target)) { Line("备份不可用"); continue; }
                    if (!latest.TryAdd(op.Path,op))
                    {
                        var newer = latest[op.Path];
                        ButtonFor($"与 {newer.Time.LocalDateTime:g} 的版本比较",async token =>
                        {
                            string diff = await store.Run("版本比较",ct =>
                            {
                                string a = vault.Verify(op, ct), b = vault.Verify(newer, ct);
                                if (op.Hash == newer.Hash)
                                    return op.Snapshot == null || newer.Snapshot == null ? "主数据流相同" :
                                        op.Snapshot.Key == newer.Snapshot.Key ? "内容相同" : UiText.T("仅备用数据流不同");
                                var left = PreviewReader.Read(a,ct,op.Path).Split('\n');
                                var right = PreviewReader.Read(b,ct,newer.Path).Split('\n');
                                var changes = Enumerable.Range(0,Math.Max(left.Length,right.Length))
                                    .Where(i => left.ElementAtOrDefault(i) != right.ElementAtOrDefault(i))
                                    .Take(50).Select(i => $"{i+1} − {left.ElementAtOrDefault(i)}\n    + {right.ElementAtOrDefault(i)}");
                                return "哈希不同 · 仅比较预览范围，最多 50 行\n" + string.Join("\n",changes);
                            },token);
                            rows.Children.Insert(0,Label(diff));
                        },rows);
                    }
                    ButtonFor("校验并预览主数据流",async token =>
                    {
                        var text = await store.Run("预览版本",ct => PreviewReader.Read(vault.Verify(op, ct),ct,op.Path),token);
                        rows.Children.Insert(0,Label(text[..Math.Min(4096,text.Length)]));
                    },rows);
                    ButtonFor(op.Snapshot == null ? UiText.T("恢复旧版主数据流 · 不覆盖") : "恢复 · 不覆盖",async token =>
                    {
                        var to = dest.Text.Length == 0 ? op.Path : dest.Text;
                        await store.Run("恢复",ct => { vault.Restore(op,to,ct); return true; },token);
                        Refresh();
                    },rows);
                }
                else if (op.Action == "Delete" && op.Batch != null && batches.Add(op.Batch))
                    ButtonFor("检查整批删除是否可恢复",async token =>
                    {
                        var plan = await store.Run("检查删除批次",ct => vault.PlanDeleted(op.Batch,ct),token);
                        rows.Children.Clear();
                        Line($"恢复 {plan.Length} 项 · 不覆盖，若中断已恢复项保留");
                        if (plan.Any(item => item.Snapshot == null)) Line(UiText.T("旧快照仅恢复主数据流。"));
                        foreach (var item in plan) Line(item.Path);
                        ButtonFor("确认整批恢复至原路径",async ct =>
                        {
                            await store.Run("整批恢复",t => { vault.RestoreDeleted(op.Batch,plan,t); return true; },ct);
                            Refresh();
                        },rows);
                    },rows);
                else if (op.Action is "Rename" or "撤销" or "重做" && op.Hash != null && op.Identity != null)
                    ButtonFor(op.Action == "撤销" ? "重做重命名" : "撤销重命名",async token =>
                    {
                        await store.Run("逆转",_ => { vault.Reverse(op); return true; },token);
                        Refresh();
                    },rows);
                else Line("仅操作记录");
            }
            if (rows.Children.Count == 0) Line("没有匹配的历史记录");
        }
        filter.TextChanged += (_,_) => rows.Children.Clear();
        Refresh();
    }

    void Disk()
    {
        var root = Input("分析目录",Root);
        var allocated = new CheckBox { Content = "按实际分配字节统计" };
        fields.Children.Add(allocated);
        ButtonFor("每日记录此目录空间 · 仅运行期间，文件自动化页可停止",_ =>
        {
            MikaApplication.Scheduler.Set(new("磁盘 " + root.Text,root.Text,1440,DateTimeOffset.UtcNow,null));
            return Task.CompletedTask;
        });
        ButtonFor("分析空间",async token =>
        {
            var path = root.Text;
            var report = await store.Run("空间分析",ct => DiskReport.Scan(store,path,ct),token);
            rows.Children.Clear();
            long Size(DiskItem f) => allocated.IsChecked == true ? f.Allocation : f.Bytes;
            var total = report.Files.Sum(Size);
            Line($"{total:N0} B · {report.Files.Length} 个独立文件 · 跳过 {report.Skipped} 项");
            TreeMap(report,Size,path);
            Trend(path);
            foreach (var file in report.Files.Where(f => f.Bytes > 104857600 && f.Modified < DateTime.Now.AddDays(-180))
                .OrderByDescending(f => f.Bytes).Take(10))
                Line($"复核建议 · 超过 100 MiB 且半年未修改 · 用途未知，高风险，低置信 · 最多 {(file.Links == 1 ? file.Allocation : 0):N0} B · {file.Path}");
            foreach (var group in report.Files.GroupBy(f => Path.GetDirectoryName(f.Path)!).OrderByDescending(g => g.Sum(Size)).Take(12))
            {
                long bytes = group.Sum(Size);
                ButtonFor($"{group.Key} · {bytes:N0} B",_ => { navigate = group.Key; return Task.CompletedTask; },rows);
                rows.Children.Add(new ProgressBar { Maximum = Math.Max(1,total), Value = bytes });
            }
            Line("点击进入目录 · 仅计直接包含的文件");
            foreach (var g in report.Files.GroupBy(f => Path.GetExtension(f.Path),StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Sum(Size)).Take(20))
                Line($"{g.Key} · {g.Count()} 项 · {g.Sum(Size):N0} B");
            ButtonFor("在文件列表查看最大的 100 项",_ =>
            {
                Results(report.Files.OrderByDescending(Size).Take(100).Select(f => new Entry(f.Path,false,f.Path,f.Modified,f.Bytes)).ToArray());
                return Task.CompletedTask;
            },rows);
            foreach (var s in store.List<SpaceSample>("space").Where(s => s.Root == path).Take(12))
                Line($"{s.Time.LocalDateTime:g} · 逻辑 {s.Bytes:N0} B · 分配 {s.Allocated:N0} B · 剩余 {s.Free:N0} B");
        });
        var threshold = new Slider { Header = "图片相似度阈值 (%)", Minimum = 60, Maximum = 100, Value = 90 };
        fields.Children.Add(threshold);
        ButtonFor("对比相似图片 · 前 1000 张",token => Photos(root.Text,threshold.Value / 100,token));
        var strategy = Select("保留最新","保留最旧","优先目录","指定文件");
        fields.Children.Add(strategy);
        var preferred = Input("优先目录或指定保留文件的完整路径");
        ButtonFor("查找重复文件",async token =>
        {
            string path = root.Text;
            var groups = await store.Run("查重",ct => DiskReport.Scan(store,path,ct).Duplicates(ct).Take(100).ToArray(),token);
            rows.Children.Clear();
            Line($"显示 {groups.Length} 组，最多 100 组。可调整保留策略后逐组复核，硬链接不列为处理候选。");
            foreach (var group in groups)
            {
                foreach (var f in group) Line($"{f.Modified:g} {f.Path}");
                ButtonFor("逐字节复核并生成本组处理计划",async ct =>
                {
                    var keep = DiskReport.Keep(group,(string)strategy.SelectedItem,preferred.Text);
                    var plan = await store.Run("重复复核",t => DiskReport.VerifyPlan(group,keep,t),ct);
                    rows.Children.Clear();
                    Line($"保留 {keep.Path} · {plan.Length} 项可处理 · 预计最多释放 {plan.Sum(f => f.Allocation):N0} B，备份另占空间");
                    foreach (var item in plan) Line(item.Path);
                    if (plan.Length == 0) return;
                    ButtonFor("为候选项创建快照并返回列表 · 不自动删除",async t =>
                    {
                        await store.Run("重复文件备份",cancel =>
                        {
                            var vault = new Versions(store);
                            foreach (var file in DiskReport.VerifyPlan(group,keep,cancel))
                            {
                                cancel.ThrowIfCancellationRequested();
                                vault.Save(file.Path,"查重", token: cancel);
                            }
                            return true;
                        },t);
                        Results(plan.Select(f => new Entry(f.Path,false,f.Path,f.Modified,f.Bytes)).ToArray());
                    },rows);
                },rows);
                ButtonFor("查看本组 · 可在列表中选择快照",_ =>
                {
                    Results(group.Select(f => new Entry(f.Path,false,f.Path,f.Modified,f.Bytes)).ToArray());
                    return Task.CompletedTask;
                },rows);
            }
        });
    }

    void Spaces()
    {
        var name = Input("工作空间名称");
        var query = Input("动态搜索 · 留空只显示引用");
        var icon = Input("图标","★");
        var group = Input("分组");
        var order = Input("顺序","0");
        var color = Select("Blue","Orange","Green","Purple");
        fields.Children.Add(color);
        var tags = Input("选中项标签或组合筛选 · 逗号分隔");
        var json = Input("工作空间 JSON 路径 · 导入仅含本地引用与搜索");
        ButtonFor("导入 · 不覆盖",_ =>
        {
            var space = Exchange.Space(json.Text);
            if (store.List<CollectionSpace>("spaces").Any(s => s.Name == space.Name)) throw new IOException("名称已存在");
            store.Put("spaces",space.Name,space);
            Refresh();
            return Task.CompletedTask;
        });
        string[] Tags() => tags.Text.Split(',',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        ButtonFor("保存当前选择 · 同名追加或更新",_ =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) throw new IOException("请输入名称");
            var old = store.List<CollectionSpace>("spaces").FirstOrDefault(s => s.Name == name.Text);
            var refs = selection.Select(e => FileReference.Capture(e.Path,Tags())).Concat(old?.References ?? [])
                .DistinctBy(r => r.Path,StringComparer.OrdinalIgnoreCase).ToArray();
            store.Put("spaces",name.Text,new CollectionSpace(name.Text,Root,query.Text,refs,MikaApplication.Shell.CaptureTabs(),
                (string)color.SelectedItem,icon.Text,group.Text,int.Parse(order.Text)));
            Refresh();
            return Task.CompletedTask;
        });
        void Refresh()
        {
            rows.Children.Clear();
            foreach (var s in store.List<CollectionSpace>("spaces").OrderBy(s => s.Group).ThenBy(s => s.Order).ThenBy(s => s.Name))
            {
                var marker = s.Color switch { "Orange" => "🟠", "Green" => "🟢", "Purple" => "🟣", _ => "🔵" };
                Line($"{marker} {s.Icon} {s.Group} {s.Name} · {s.Root} · {s.Query}");
                Line(string.Join("  ",s.References.SelectMany(r => r.Tags.Distinct()).GroupBy(t => t).Select(g => $"{g.Key} × {g.Count()}")));
                ButtonFor("改为上方填写的新名称",_ =>
                {
                    if (string.IsNullOrWhiteSpace(name.Text) || store.List<CollectionSpace>("spaces").Any(x => x.Name == name.Text))
                        throw new IOException("请输入未使用的工作空间名称");
                    store.Put("spaces",name.Text,s with { Name=name.Text });
                    store.Put<CollectionSpace?>("spaces",s.Name,null);
                    Refresh();
                    return Task.CompletedTask;
                },rows);
                if (selection.Length > 0)
                    foreach (bool add in new[]{true,false})
                        ButtonFor(add ? "为已选引用追加标签" : "从已选引用移除标签",_ =>
                        {
                            var ids = selection.Select(e => FileReference.Capture(e.Path).Identity).ToHashSet();
                            var labels = Tags();
                            var refs = s.References.Select(r => !ids.Contains(r.Identity) ? r : r with {
                                Tags=(add ? r.Tags.Union(labels,StringComparer.OrdinalIgnoreCase)
                                    : r.Tags.Except(labels,StringComparer.OrdinalIgnoreCase)).ToArray() }).ToArray();
                            store.Put("spaces",s.Name,s with { References=refs });
                            Refresh();
                            return Task.CompletedTask;
                        },rows);
                ButtonFor("导出引用和条件 · 包含本地路径",_ =>
                {
                    Exchange.Export(json.Text,s with { Tabs=[] });
                    return Task.CompletedTask;
                },rows);
                if (s.Tabs.Length > 0) ButtonFor("恢复标签和分栏 · 保留固定或忙碌的标签",_ =>
                {
                    restoreTabs = s.Tabs;
                    return Task.CompletedTask;
                },rows);
                foreach (var r in s.References.Take(50)) Line($"{(r.Valid() ? "" : "失效")} {r.Path} {string.Join(", ",r.Tags)}");
                ButtonFor("打开集合",async token =>
                {
                    var filter = Tags();
                    Results(await store.Run("集合",ct => s.Resolve(store,filter,ct),token));
                },rows);
                ButtonFor("删除工作空间 · 保留原文件",_ =>
                {
                    store.Put<CollectionSpace?>("spaces",s.Name,null);
                    Refresh();
                    return Task.CompletedTask;
                },rows);
            }
        }
        Refresh();
    }

    void Graph()
    {
        var scope = Input("项目目录",Root);
        fields.Children.Add(Label(DependencyGraph.Limits));
        ButtonFor("分析引用与删除风险",async token =>
        {
            var path = scope.Text;
            var graph = pane.LastGraph = await store.Run("依赖",ct => DependencyGraph.Analyze(path,ct),token);
            rows.Children.Clear();
            Line($"发现 {graph.Edges.Count} 条引用，跳过 {graph.Skipped.Count} 项");
            foreach (var edge in graph.Mutual().Take(20)) Line($"双向循环候选 · {edge.Source} ↔ {edge.Target}");
            foreach (var e in selection)
            {
                var incoming = graph.Incoming(e.Path).ToArray();
                Line($"{e.Path} · {(incoming.Length > 0 ? "高风险" : "风险未知")} · {incoming.Length} 条反向引用");
                foreach (var item in incoming.Take(20)) Line(item.Source);
            }
            foreach (var e in graph.Edges.Take(150))
                ButtonFor($"{e.Source} → {e.Target}\n{e.Evidence} {(e.Missing ? "未找到" : "")} {(e.Optional ? "可选" : "")}",_ =>
                {
                    navigate = Path.GetDirectoryName(e.Source);
                    return Task.CompletedTask;
                },rows);
        });
    }
}
