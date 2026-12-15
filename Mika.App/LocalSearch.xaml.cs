using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Mika.Core;
using Windows.System;

namespace Mika;

public sealed partial class LocalSearch : UserControl
{
    readonly string? directory;
    readonly ILocalQueryModel model;
    readonly bool wholeDrive;
    readonly Windows.UI.ViewManagement.UISettings ui = new();
    CancellationTokenSource? pending;
    public event Action<Entry?>? Finished;

    public LocalSearch(string? directory, string initial, bool natural, QueryEngine engine, Func<string,string> readKey)
    {
        this.directory = directory;
        model = engine == QueryEngine.Windows ? new WindowsQueryModel() : new CloudQuery(engine, readKey);
        wholeDrive = directory != null && Path.GetPathRoot(directory) == directory;
        InitializeComponent();
        ScopeLabel.Text = directory == null ? T("此电脑 · 所有本地固定磁盘 · Esc 可取消") : wholeDrive ? F("整个本地磁盘 {0} · 递归扫描可能耗时，Esc 可取消", directory) :
            F("范围 · {0} 及子目录", directory);
        ToolTipService.SetToolTip(ScopeLabel, ScopeLabel.Text);
        Natural.IsChecked = natural;
        ChangeMode(this, new RoutedEventArgs());
        Query.Text = initial;
    }

    void Reveal(object sender, RoutedEventArgs args)
    {
        Query.Focus(FocusState.Programmatic);
        if (!ReadOnlyQuery && !string.IsNullOrWhiteSpace(Query.Text)) RunSearch(sender, args);
        if (!ui.AnimationsEnabled) return;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(this);
        var compositor = visual.Compositor;
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1);
        fade.Duration = TimeSpan.FromMilliseconds(160);
        visual.StartAnimation("Opacity", fade);
    }

    void SearchKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) { args.Handled = true; Dismiss(); }
    }

    void CloseSearch(object sender, RoutedEventArgs args) => Dismiss();
    void SelectResult(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is SearchRow { Item: { } entry }) Dismiss(entry);
    }
    internal void Dismiss(Entry? selected = null)
    {
        pending?.Cancel();
        Finished?.Invoke(selected);
        Finished = null;
    }

    FileQuery? plan;
    bool ReadOnlyQuery => Natural.IsChecked == true;

    void ChangeMode(object sender, RoutedEventArgs args)
    {
        Privacy.Text = !ReadOnlyQuery ? T("点击文件定位，点击文件夹打开") :
            model is CloudQuery ? F("{0} · 预览会发送输入文字，可能计费。请勿输入隐私信息。", model.Label) :
            T("Windows 本机 AI · 无需密钥，不可用时使用规则模式（非 AI）");
        Query.PlaceholderText = ReadOnlyQuery ? T("文件名包含“海岸”的 PDF") : T("文件名或扩展名");
        ClearPlan();
    }

    void ResetResults(TextBox sender, TextBoxTextChangingEventArgs args) => ClearPlan();

    void ClearPlan()
    {
        plan = null;
        Run.Content = ReadOnlyQuery ? T("预览条件") : wholeDrive ? T("搜索整盘") : T("搜索");
        Types.Visibility = Visibility.Collapsed;
        results = [];
        Matches.ItemsSource = null;
        Matches.Visibility = Visibility.Collapsed;
        Summary.Text = ReadOnlyQuery ? T("请先核对条件，确认后每个范围最多显示 200 项。") : T("只读搜索 · 跳过链接和系统项，每个范围最多显示 200 条。");
    }

    Entry[] results = [];
    string keyword = "";
    string details = "";

    void Highlight(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        var block = (TextBlock)sender;
        block.TextHighlighters.Clear();
        if (args.NewValue is not SearchRow { Item: not null } row || keyword.Length == 0) return;
        var marker = new Microsoft.UI.Xaml.Documents.TextHighlighter
        {
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["MikaBrand"],
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        for (int start = 0; start < row.Label.Length;)
        {
            int index = row.Label.IndexOf(keyword, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;
            marker.Ranges.Add(new() { StartIndex = index, Length = keyword.Length });
            start = index + keyword.Length;
        }
        if (marker.Ranges.Count > 0) block.TextHighlighters.Add(marker);
    }

    long lastArrival;
    int stackDelay;

    void ResultArrived(object sender, RoutedEventArgs args)
    {
        if (sender is not Grid { DataContext: SearchRow { IsResult: true } } row) return;
        long now = Environment.TickCount64;
        stackDelay = now - lastArrival > 60 ? 0 : Math.Min(120, stackDelay + 18);
        lastArrival = now;
        Motion.Reflow(row, 0, 18, stackDelay);
    }

    void FilterResults(object sender, SelectionChangedEventArgs args)
    {
        if (Types.SelectedItem is not string type) return;
        var visible = type == T("全部类型") ? results : results.Where(e => SearchRow.FileType(e) == type).ToArray();
        Matches.ItemsSource = SearchRow.Build(directory, visible).ToArray();
        Matches.Visibility = visible.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Summary.Text = F("共 {0} 项 · 当前显示 {1} 项", results.Length, visible.Length) + details;
    }

    SearchPage Scan(string word, FileQuery? confirmed, CancellationToken token, IProgress<SearchProgress> progress, Action<Entry> found)
    {
        Func<Entry, bool> matches = confirmed == null ? static _ => true : confirmed.Matches;
        SearchPage Read(string root) => LocalFiles.Search(root, matches, token, includeFolders: confirmed == null,
            nameContains: confirmed == null ? word : confirmed.NameFilter, progress: progress.Report, found: found);
        if (directory != null) return Read(directory);

        var drives = DriveInfo.GetDrives();
        var pages = new SearchPage[drives.Length];
        // Keep drive order and the per-drive limit while bounding concurrent I/O.
        Parallel.For(0, drives.Length, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, i =>
        {
            try
            {
                var drive = drives[i];
                pages[i] = drive.DriveType == DriveType.Fixed ? Read(drive.Name) : new([], false, 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pages[i] = new([], false, 1);
            }
        });
        return new(pages.SelectMany(p => p.Items).ToArray(), pages.Any(p => p.Truncated), pages.Sum(p => p.Skipped));
    }

    void QueryKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        if (plan == null && !e.KeyStatus.WasKeyDown) RunSearch(sender, e);
    }

    async void RunSearch(object sender, RoutedEventArgs args)
    {
        if (pending != null) return;
        string word = Query.Text.Trim();
        if (word.Length == 0) { Summary.Text = T("请输入文件名或扩展名。"); return; }
        using var source = new CancellationTokenSource();
        pending = source;
        var pump = DispatcherQueue.CreateTimer();
        pump.Interval = TimeSpan.FromMilliseconds(32);
        CancelButton.Focus(FocusState.Programmatic);
        Natural.IsEnabled = Query.IsEnabled = Run.IsEnabled = false;
        Types.Visibility = Visibility.Collapsed;
        results = [];
        Matches.ItemsSource = null;
        Summary.Text = T("正在搜索，关闭可取消…");
        SearchProgressBar.Visibility = Visibility.Visible;
        SearchProgressBar.IsIndeterminate = true;
        try
        {
            if (ReadOnlyQuery && plan == null)
            {
                Summary.Text = T("正在本机解析条件…");
                plan = await FileQuery.PlanAsync(word, model, source.Token);
                Summary.Text = plan.Preview;
                Run.Content = wholeDrive ? T("确认整盘查询") : T("确认查询");
                return;
            }
            var confirmed = plan;
            var counts = new Dictionary<string, SearchProgress>();
            var progress = new Progress<SearchProgress>(p =>
            {
                if (pending != source || source.IsCancellationRequested) return;
                counts[Path.GetPathRoot(p.Directory)!] = p;
                Summary.Text = F("已扫描 {0:N0} 项 · 已找到 {1:N0} 项 · Esc 可取消", counts.Values.Sum(v => v.Scanned), counts.Values.Sum(v => v.Found));
                ScanPath.Text = p.Directory;
                ToolTipService.SetToolTip(ScanPath, p.Directory);
                ScanPath.Visibility = Visibility.Visible;
            });
            keyword = confirmed == null ? word : confirmed.NameFilter ?? "";
            var queue = new System.Collections.Concurrent.ConcurrentQueue<Entry>();
            var live = new System.Collections.ObjectModel.ObservableCollection<SearchRow>();
            Matches.ItemsSource = live;
            Matches.Visibility = Visibility.Collapsed;
            pump.Tick += (_, _) =>
            {
                if (pending != source || source.IsCancellationRequested) return;
                for (int i = 0; i < 16 && queue.TryDequeue(out var item); i++)
                    live.Add(new(0, item.Location, item.Glyph,
                        item.Name, item.Path, item));
                if (live.Count > 0) Matches.Visibility = Visibility.Visible;
            };
            pump.Start();
            var page = await Task.Run(() => Scan(word, confirmed, source.Token, progress, queue.Enqueue), source.Token);
            pump.Stop();
            if (source.IsCancellationRequested) return;
            results = page.Items.ToArray();
            details = (page.Truncated ? T(" · 已截断，每个范围最多 200 项") : "") +
                (page.Skipped > 0 ? F(" · 跳过 {0} 项", page.Skipped) : "") +
                (confirmed == null ? "" : "\n" + confirmed.Preview);
            Types.SelectedIndex = -1;
            Types.ItemsSource = results.Select(SearchRow.FileType).Distinct().Order().Prepend(T("全部类型")).ToArray();
            Types.SelectedIndex = 0;
            Types.Visibility = results.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { Summary.Text = T("已取消"); }
        catch (Exception ex) { Summary.Text = ex.Message; }
        finally
        {
            pump.Stop();
            pending = null;
            SearchProgressBar.IsIndeterminate = false;
            SearchProgressBar.Visibility = ScanPath.Visibility = Visibility.Collapsed;
            Natural.IsEnabled = Query.IsEnabled = Run.IsEnabled = true;
            if (!source.IsCancellationRequested) Query.Focus(FocusState.Programmatic);
        }
    }
}
