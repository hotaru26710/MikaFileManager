using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

internal sealed partial class FeatureHub(BrowserPane pane, Entry[] selection)
{
    readonly PlatformStore store = PlatformStore.Current!;
    readonly StackPanel fields = new() { Spacing = 8 };
    readonly StackPanel rows = new() { Spacing = 6 };
    readonly TextBlock status = new() { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed };
    readonly Button stop = new() { Content = T("取消"), Visibility = Visibility.Collapsed };
    CancellationTokenSource? running;
    LayoutState[]? restoreTabs;
    string Root => pane.Model.Current;
    static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    void Line(string text) => rows.Children.Add(Label(text));
    TextBox Input(string header, string value = "")
    {
        var input = new TextBox { Header = header, Text = value };
        fields.Children.Add(input);
        return input;
    }
    static ComboBox Select(params string[] options) => new() { ItemsSource = options, SelectedIndex = 0 };
    void ButtonFor(string label, Func<CancellationToken,Task> action, StackPanel? parent = null)
    {
        var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
        button.Click += async (_,_) =>
        {
            if (running != null) return;
            using var cancel = running = new();
            stop.Visibility = Visibility.Visible;
            fields.IsHitTestVisible = rows.IsHitTestVisible = false;
            status.Text = T("处理中…");
            var first = rows.Children.FirstOrDefault();
            try
            {
                await action(cancel.Token);
                if (status.Text == T("处理中…")) status.Text = T("完成");
                if (rows.Children.Count > 0 && first != rows.Children[0]) pane.AnimatePage(rows, 9);
            }
            catch (OperationCanceledException) { status.Text = T("已取消"); }
            catch (Exception ex) { status.Text = ex.Message; }
            finally
            {
                running = null;
                stop.Visibility = Visibility.Collapsed;
                fields.IsHitTestVisible = rows.IsHitTestVisible = true;
            }
            if (restoreTabs != null || results != null || navigate != null) await ApplyNavigation();
        };
        (parent ?? fields).Children.Add(button);
    }

    public FrameworkElement Build(string page)
    {
        Action render = page switch
        {
            "文件时光机" => History, "智能磁盘管家" => Disk, "工作空间" => Spaces,
            "文件自动化" => Rules, "依赖分析" => Graph, "跨设备共享" => Sharing,
            "远程设备" => Devices, "AI 助手" => Assistant, "插件管理" => Plugins,
            "任务中心" => Tasks, _ => throw new ArgumentException(nameof(page))
        };
        render();
        stop.Click += (_,_) => running?.Cancel();
        var body = new StackPanel { Spacing = 12, Children = { status, stop } };
        status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_,_) =>
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        if (page == "任务中心")
        {
            var pause = new Button { Content = "暂停或继续后台扫描" };
            pause.Click += (_,_) =>
            {
                var active = PlatformJob.All.FirstOrDefault(j => j.Active);
                if (active == null) { status.Text = "没有可暂停的后台扫描"; return; }
                active.Pause(!active.Paused);
                status.Text = $"{active.Name} · {(active.Paused ? "请求暂停" : "继续")} · 检查点 {active.Steps}";
            };
            body.Children.Add(pause);
        }
        var columns = new Grid { ColumnSpacing = 20, RowSpacing = 12 };
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        columns.Children.Add(fields);
        columns.Children.Add(rows);
        body.Children.Add(columns);
        bool? sideBySide = null;
        void Arrange()
        {
            bool wide = columns.ActualWidth >= 800 && rows.Children.Count > 0;
            if (sideBySide == wide) return;
            sideBySide = wide;
            columns.ColumnSpacing = wide ? 20 : 0;
            columns.ColumnDefinitions[0].Width = new GridLength(wide ? .46 : 1, GridUnitType.Star);
            columns.ColumnDefinitions[1].Width = wide ? new GridLength(.54, GridUnitType.Star) : new GridLength(0);
            Grid.SetColumn(rows, wide ? 1 : 0);
            Grid.SetRow(rows, wide ? 0 : 1);
        }
        columns.SizeChanged += (_,_) => Arrange();
        rows.SizeChanged += (_,_) => Arrange();
        Arrange();
        if (page is "跨设备共享" or "远程设备")
            body.Unloaded += async (_,_) =>
            {
                if (host == null && remote == null) return;
                running?.Cancel();
                try { await Disconnect(); status.Text = T("连接已停止"); }
                catch (Exception error) { status.Text = error.Message; }
            };
        return body;
    }

    async Task Disconnect()
    {
        broadcast?.Cancel();
        remote?.Dispose();
        remote = null;
        var previous = host;
        host = null;
        if (previous != null) await previous.DisposeAsync();
    }

    public async Task<bool> TryClose()
    {
        if (host?.Pending.Length > 0)
        {
            status.Text = T("仍有待接收文件");
            return false;
        }
        if (running != null)
        {
            status.Text = T("请先结束当前任务");
            return false;
        }
        await Disconnect();
        return true;
    }

    async Task ApplyNavigation()
    {
        // Each action consumes its own navigation request. Leaving it set would
        // replay the old restore/results/navigation after every later button.
        var tabs = restoreTabs;
        var entries = results;
        var path = navigate;
        restoreTabs = null;
        results = null;
        navigate = null;
        try
        {
            if (tabs != null) MikaApplication.Shell.OpenLayouts(tabs);
            else if (entries != null) pane.Model.ShowResults(entries);
            else if (path != null) await pane.Model.Navigate(path);
        }
        catch (Exception ex) { pane.Model.Status = ex.Message; }
    }

    void Tasks()
    {
        var kind = Select("任务记录","空间采样","操作记录（快照除外）");
        fields.Children.Add(kind);
        var limit = Input("保留条数 · 下次写入时清除超量旧记录","10000");
        ButtonFor("更新所选上限",_ =>
        {
            store.SetLimit(new[]{"jobs","space","history"}[kind.SelectedIndex],int.Parse(limit.Text));
            return Task.CompletedTask;
        });
        ButtonFor("刷新",_ => { Refresh(); return Task.CompletedTask; });
        void Refresh()
        {
            rows.Children.Clear();
            foreach (var job in PlatformJob.All)
            {
                Line($"{job.Name} · {(job.Active ? job.Paused ? "已请求暂停" : "执行中" : "等待")} · 检查点 {job.Steps}");
                if (!job.Active) ButtonFor("移到队首",_ => { job.Prioritize(); Refresh(); return Task.CompletedTask; },rows);
                ButtonFor("取消此任务",_ => { job.Cancel(); return Task.CompletedTask; },rows);
            }
            Line("最近任务 · 暂停在扫描检查点生效，传输任务请查看右下角");
            foreach (var job in store.List<string>("jobs").Take(100)) Line(job);
        }
        Refresh();
    }

    void Rules()
    {
        var name = Input("规则名称","文档快照");
        var root = Input("① 手动触发 · 扫描范围",selection.Length == 1 && selection[0].Folder ? selection[0].Path : Root);
        var query = Input("② 条件 · 搜索表达式","ext:txt");
        fields.Children.Add(Label("③ 匹配时执行 · 未匹配则跳过"));
        var action = Select("快照","复制","报告");
        fields.Children.Add(action);
        Nodes(root,query,action);
        var destination = Input("复制目标 · 已存在的目录");
        var minutes = Input("定时间隔（分钟）· 仅运行期间生效","60");
        fields.Children.Add(Label("事件触发 · 仅应用运行期间，启动和传输完成会重新扫描范围"));
        var trigger = Select(RuleScheduler.Events);
        fields.Children.Add(trigger);
        var enabled = new CheckBox { Content = "允许手动执行" };
        fields.Children.Add(enabled);
        var json = Input("规则 JSON 文件路径");
        var templates = Select("选择模板","截图归档","大文件报告","目录备份","项目配置保护","下载 ZIP 归档");
        fields.Children.Add(templates);
        templates.SelectionChanged += (_,_) =>
        {
            if (templates.SelectedIndex <= 0) return;
            var (condition,operation) = templates.SelectedIndex switch
            {
                1 => ("ext:png","复制"), 2 => ("size:>1GB","报告"), 3 => ("type:file","复制"),
                4 => ("ext:json","快照"), _ => ("ext:zip","复制")
            };
            Load(new((string)templates.SelectedItem,root.Text,condition,operation,""));
        };
        ButtonFor("导入到表单 · 默认停用",_ =>
        {
            Load(Exchange.Rule(json.Text));
            return Task.CompletedTask;
        });
        ButtonFor("导出当前规则 · 不覆盖",_ =>
        {
            Exchange.Export(json.Text,Read());
            return Task.CompletedTask;
        });
        Workflow Read() => new(name.Text,root.Text,query.Text,(string)action.SelectedItem,destination.Text,enabled.IsChecked == true);
        ButtonFor("保存规则 · 同名更新", _ =>
        {
            store.Put("rules",name.Text,Read());
            return Task.CompletedTask;
        });
        ButtonFor("预演", async token =>
        {
            rows.Children.Clear();
            var rule = Read();
            var plan = await store.Run("规则预演",rule.Plan,token);
            Line($"{plan.Length} 项 · {rule.Action} · 复制和快照将写入磁盘");
            foreach (var step in plan) Line(step.Path + " → " + step.Target);
            if (rule.Enabled && rule.Action is "报告" or "快照")
                ButtonFor("保存并授权所选事件 · 包括今后匹配项",_ =>
                {
                    if (Read() != rule) throw new IOException("请重新预演");
                    store.Put("rules",rule.Name,rule);
                    MikaApplication.Scheduler.Watch(new(rule,(string)trigger.SelectedItem));
                    return Task.CompletedTask;
                },rows);
            if (rule.Enabled && rule.Action is "报告" or "快照")
                ButtonFor("保存并按间隔执行 · 包括今后匹配的文件",_ =>
                {
                    if (Read() != rule || string.IsNullOrWhiteSpace(rule.Name)) throw new IOException("请核对名称并重新预演");
                    int interval = int.Parse(minutes.Text);
                    store.Put("rules",rule.Name,rule);
                    MikaApplication.Scheduler.Set(new("规则 " + rule.Name,rule.Root,interval,DateTimeOffset.UtcNow.AddMinutes(interval),rule));
                    return Task.CompletedTask;
                },rows);
            if (rule.Enabled && plan.Length > 0) ButtonFor("确认执行以上计划",async ct =>
            {
                if (Read() != rule) throw new IOException("参数已变化，请重新预演");
                var count = await store.Run("自动化",t => rule.Execute(store,plan,t),ct);
                rows.Children.Clear();
                Line($"完成 {count} 项");
            },rows);
        });
        ButtonFor("紧急停止并移除全部事件和定时计划",_ =>
        {
            MikaApplication.Scheduler.Stop(true);
            rows.Children.Clear();
            return Task.CompletedTask;
        });
        foreach (var schedule in store.List<Schedule>("schedules"))
            fields.Children.Add(Label($"{schedule.Id} · {schedule.Minutes} 分钟 · 下次 {schedule.Next.LocalDateTime:g}"));
        foreach (var watch in store.List<WatchRule>("events"))
            fields.Children.Add(Label($"{watch.Rule.Name} · {watch.Trigger} · {watch.Rule.Root}"));
        void Load(Workflow rule)
        {
                name.Text = rule.Name;
                root.Text = rule.Root;
                query.Text = rule.Query;
                destination.Text = rule.Destination;
                action.SelectedItem = rule.Action;
                enabled.IsChecked = rule.Enabled;
                rows.Children.Clear();
        }
        foreach (var rule in store.List<Workflow>("rules").ToArray())
            ButtonFor("载入 · " + rule.Name,_ =>
            {
                Load(rule);
                return Task.CompletedTask;
            });
    }
}
