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
    readonly bool wholeDrive, openedEmpty;
    CancellationTokenSource? pending;
    public event Action<Entry?>? Finished;
    public event Action? BackgroundRequested;
    public event Action? StateChanged;

    public LocalSearch(string? directory, string initial, bool natural, QueryEngine engine, Func<string,string> readKey)
    {
        this.directory = directory;
        openedEmpty = string.IsNullOrWhiteSpace(initial);
        model = engine == QueryEngine.Windows ? new WindowsQueryModel() : new CloudQuery(engine, readKey);
        wholeDrive = directory != null && Path.GetPathRoot(directory) == directory;
        InitializeComponent();
        ScopeLabel.Text = directory ?? T("所有驱动器");
        ToolTipService.SetToolTip(ScopeLabel, ScopeLabel.Text);
        Natural.IsChecked = natural;
        ChangeMode(this, new RoutedEventArgs());
        Query.Text = initial;
    }

    public bool IsWorking => pending != null;
    public int Found => pending != null ? found : results.Length;
    public bool HasSession => pending != null || results.Length > 0 || plan != null || Query.Text.Trim().Length > 0;
    int found;
    bool revealed;

    internal bool MatchesRequest(string? scope, string initial, bool natural) =>
        directory == scope && ReadOnlyQuery == natural &&
        (openedEmpty && string.IsNullOrWhiteSpace(initial) || Query.Text.Trim() == initial.Trim());

    void Reveal(object sender, RoutedEventArgs args)
    {
        if (revealed) return;
        revealed = true;
        Resume();
        if (!ReadOnlyQuery && !string.IsNullOrWhiteSpace(Query.Text) && plan == null && results.Length == 0) RunSearch(sender, args);
    }

    void SearchKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) { args.Handled = true; Minimize(); }
    }

    void CloseSearch(object sender, RoutedEventArgs args) => Minimize();
    void StopSearch(object sender, RoutedEventArgs args) => Stop();

    void SelectResult(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is SearchRow { Item: { } entry }) Complete(entry);
    }

    internal void Stop() => Complete(null);

    void Complete(Entry? selected)
    {
        CancelScan();
        var handler = Finished;
        Finished = null;
        handler?.Invoke(selected);
    }

    internal void Minimize()
    {
        if (!HasSession) { Stop(); return; }
        BackgroundRequested?.Invoke();
    }

    internal void Resume()
    {
        Query.Focus(FocusState.Programmatic);
        Query.SelectAll();
    }

    void NotifyState()
    {
        StopButton.Visibility = HasSession ? Visibility.Visible : Visibility.Collapsed;
        StateChanged?.Invoke();
    }

    void ClearQuery(object sender, RoutedEventArgs args)
    {
        Query.Text = "";
        Query.Focus(FocusState.Programmatic);
    }

    void QueryChanged(object sender, TextChangedEventArgs args)
    {
        QueryClear.Visibility = Query.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NotifyState();
    }

    FileQuery? plan;
    bool ReadOnlyQuery => Natural.IsChecked == true;

    void ChangeMode(object sender, RoutedEventArgs args)
    {
        Privacy.Visibility = ReadOnlyQuery ? Visibility.Visible : Visibility.Collapsed;
        Privacy.Text = !ReadOnlyQuery ? "" :
            model is CloudQuery ? F("云端 {0} · 可能计费", model.Label) : T("本机处理");
        Query.PlaceholderText = ReadOnlyQuery ? T("关键词") : T("文件名或扩展名");
        ClearPlan();
    }

    void ResetResults(TextBox sender, TextBoxTextChangingEventArgs args) => ClearPlan();

    void CancelScan()
    {
        if (pending == null) return;
        var old = pending;
        EndScan();
        old.Cancel();
    }

    void EndScan()
    {
        pending = null;
        SearchProgressBar.IsIndeterminate = false;
        SearchProgressBar.Visibility = ScanPath.Visibility = Visibility.Collapsed;
        Run.IsEnabled = true;
    }

    void ClearPlan()
    {
        CancelScan();
        plan = null;
        Run.Content = wholeDrive ? T("搜索整盘") : T("搜索");
        Types.Visibility = Visibility.Collapsed;
        results = [];
        found = 0;
        Matches.ItemsSource = null;
        Matches.Visibility = Visibility.Collapsed;
        Summary.Text = "";
        NotifyState();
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

    void FilterResults(object sender, SelectionChangedEventArgs args)
    {
        if (Types.SelectedItem is not string type) return;
        var visible = type == T("全部类型") ? results : results.Where(e => SearchRow.FileType(e) == type).ToArray();
        Matches.ItemsSource = SearchRow.Build(directory, visible).ToArray();
        Matches.Visibility = visible.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Summary.Text = (visible.Length == results.Length ? F("{0} 项", results.Length) : F("{0} / {1} 项", visible.Length, results.Length)) + details;
    }

    SearchPage Scan(string word, FileQuery? confirmed, CancellationToken token, IProgress<SearchProgress> progress, Action<Entry> foundEntry)
    {
        Func<Entry, bool> matches = confirmed == null ? static _ => true : confirmed.Matches;
        SearchPage Read(string root) => LocalFiles.Search(root, matches, token, includeFolders: confirmed == null,
            nameContains: confirmed == null ? word : confirmed.NameFilter, progress: progress.Report, found: foundEntry);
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
        // With a confirmed plan Enter runs the query; otherwise it requests the preview.
        if (!e.KeyStatus.WasKeyDown) RunSearch(sender, e);
    }

    async void RunSearch(object sender, RoutedEventArgs args)
    {
        if (pending != null) return;
        string word = Query.Text.Trim();
        if (word.Length == 0) { Summary.Text = T("请输入文件名或扩展名。"); return; }
        using var source = new CancellationTokenSource();
        pending = source;
        found = 0;
        var pump = DispatcherQueue.CreateTimer();
        pump.Interval = TimeSpan.FromMilliseconds(32);
        Run.IsEnabled = false;
        Types.Visibility = Visibility.Collapsed;
        results = [];
        Matches.ItemsSource = null;
        Summary.Text = T("搜索中…");
        SearchProgressBar.Visibility = Visibility.Visible;
        SearchProgressBar.IsIndeterminate = true;
        NotifyState();
        try
        {
            if (ReadOnlyQuery && plan == null)
            {
                Summary.Text = T("解析中…");
                var parsed = await FileQuery.PlanAsync(word, model, source.Token);
                if (pending != source) return;
                plan = parsed;
                Summary.Text = plan.Preview;
                Run.Content = T("确定");
                return;
            }
            var confirmed = plan;
            Run.Content = wholeDrive ? T("搜索整盘") : T("搜索");
            var counts = new Dictionary<string, SearchProgress>();
            var progress = new Progress<SearchProgress>(p =>
            {
                if (pending != source || source.IsCancellationRequested) return;
                counts[Path.GetPathRoot(p.Directory)!] = p;
                found = counts.Values.Sum(v => v.Found);
                Summary.Text = F("已扫描 {0:N0} · 找到 {1:N0}", counts.Values.Sum(v => v.Scanned), found);
                ScanPath.Text = p.Directory;
                ToolTipService.SetToolTip(ScanPath, p.Directory);
                ScanPath.Visibility = Visibility.Visible;
                NotifyState();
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
            if (pending != source || source.IsCancellationRequested) return;
            results = page.Items.ToArray();
            found = results.Length;
            details = (page.Truncated ? " · " + T("已达上限") : "") +
                (page.Skipped > 0 ? " · " + F("跳过 {0}", page.Skipped) : "") +
                (confirmed == null ? "" : "\n" + confirmed.Preview);
            Types.SelectedIndex = -1;
            Types.ItemsSource = results.Select(SearchRow.FileType).Distinct().Order().Prepend(T("全部类型")).ToArray();
            Types.SelectedIndex = 0;
            Types.Visibility = results.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (results.Length == 0)
            {
                Matches.Visibility = Visibility.Collapsed;
                Summary.Text = F("{0} 项", 0) + details;
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (pending == source) Summary.Text = ex.Message;
            else System.Diagnostics.Trace.TraceError(ex.ToString());
        }
        finally
        {
            pump.Stop();
            if (pending == source)
            {
                EndScan();
                NotifyState();
            }
        }
    }
}
