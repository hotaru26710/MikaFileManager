using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;
using System.Security.Cryptography;
using System.Text;

namespace Mika;

public sealed partial class BrowserPane
{
    static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mika");

    readonly Dictionary<string, Catalog> catalogs = new(StringComparer.OrdinalIgnoreCase);
    void ClearCatalogs()
    {
        foreach (var cat in catalogs.Values) cat.Dispose();
        catalogs.Clear();
    }

    internal event Action<bool>? LocalRequested;

    internal string SearchText => Model.InComputer ? GlobalBox.Text : Model.Filter;

    internal void FocusSearchBox()
    {
        var box = Model.InComputer ? GlobalBox : FilterBox;
        box.Focus(FocusState.Keyboard);
        box.SelectAll();
    }

    void SubmitGlobal(object sender, RoutedEventArgs args) => LocalRequested?.Invoke(false);

    void SubmitQuery(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key == Windows.System.VirtualKey.Escape && sender is TextBox box)
        {
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown)
            {
                box.Text = "";
                FocusList();
            }
            return;
        }
        if (args.Key != Windows.System.VirtualKey.Enter || Model.InBin) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown) LocalRequested?.Invoke(false);
    }

    (bool Searching, bool? Folders, long? Bytes, DateTime? Since) shownConditions;

    void ShowConditions()
    {
        Conditions.IsHitTestVisible = Model.Idle;
        var current = (Model.Searching, Model.FoldersOnly, Model.MinimumBytes, Model.ModifiedSince);
        if (current == shownConditions) return;
        shownConditions = current;
        Conditions.Children.Clear();
        Conditions.Visibility = Show(!Model.Searching && Model.HasConditions);
        if (Conditions.Visibility == Visibility.Collapsed) return;
        void Chip(string text, Action remove)
        {
            var button = new Button { Content = text + " ×", Padding = new Thickness(6, 2, 6, 2) };
            button.Click += (_, _) => { if (Model.Idle) remove(); };
            Conditions.Children.Add(button);
        }
        if (Model.FoldersOnly is bool folders)
            Chip(folders ? T("文件夹") : T("文件"), () => Model.SetConditions(null, Model.MinimumBytes, Model.ModifiedSince));
        if (Model.MinimumBytes != null)
            Chip("≥ 1 MiB", () => Model.SetConditions(Model.FoldersOnly, null, Model.ModifiedSince));
        if (Model.ModifiedSince != null)
            Chip(T("近 7 天"), () => Model.SetConditions(Model.FoldersOnly, Model.MinimumBytes, null));
    }

    void SearchOptions(object sender, RoutedEventArgs args)
    {
        if (InUse) return;
        var menu = Motion.Menu();
        void AddOption(string label, Action action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        AddOption(T("清除条件"), () => Model.SetConditions(null, null, null));
        foreach (bool folder in new[] { false, true })
            AddOption(folder ? T("仅文件夹") : T("仅文件"), () => Model.SetConditions(folder, Model.MinimumBytes, Model.ModifiedSince));
        AddOption(T("大小 ≥ 1 MiB"), () => Model.SetConditions(Model.FoldersOnly, 1048576, Model.ModifiedSince));
        AddOption(T("最近 7 天修改"), () => Model.SetConditions(Model.FoldersOnly, Model.MinimumBytes, DateTime.Now.AddDays(-7)));
        menu.Items.Add(new MenuFlyoutSeparator());
        AddOption(T("包含子目录…  Ctrl+F"), () => LocalRequested?.Invoke(false));
        AddOption(T("自然语言查找…  Ctrl+Q"), () => LocalRequested?.Invoke(true));
        AddOption(T("高级索引搜索…"), () => AdvancedSearch(sender, args));
        var drive = new MenuFlyoutItem { Text = F("全盘搜索 {0}…", Path.GetPathRoot(Model.Current)), IsEnabled = !string.IsNullOrWhiteSpace(Model.Filter) };
        drive.Click += Search;
        menu.Items.Add(drive);
        menu.ShowAt(DiskSearch);
    }

    async void AdvancedSearch(object sender, RoutedEventArgs args)
    {
        if (InUse) return;
        interacting = true;
        var gate = new SemaphoreSlim(1);
        CancellationTokenSource? pending = null;
        bool started = false, closed = false, rebuild = false, paused = false;
        try
        {
            Directory.CreateDirectory(DataFolder);
            var historyFile = Path.Combine(DataFolder, "history.txt");
            var savedFile = Path.Combine(DataFolder, "saved.txt");
            var panel = new StackPanel { Spacing = 8 };
            var roots = new TextBox { Header = T("搜索范围"), PlaceholderText = T("分号分隔多个路径"), Text = Model.Current };
            var skip = new TextBox { Header = T("排除目录"), PlaceholderText = T("分号分隔多个路径") };
            var query = new TextBox { MaxLength = 1024, Header = T("条件") + " · name:*.zip size:>1MB", Text = Model.Filter };
            var status = new TextBlock { Text = T("索引会缓存文件名和路径到本机。"), TextWrapping = TextWrapping.Wrap };
            var results = new ListView { Height = 180, DisplayMemberPath = "Path" };
            var shortcuts = new ComboBox { PlaceholderText = T("收藏和历史"), Width = 176 };
            void RefreshHistory() => shortcuts.ItemsSource = new[] { savedFile, historyFile }
                .Where(File.Exists).SelectMany(File.ReadAllLines).Distinct().ToArray();
            void Remember(string file)
            {
                var old = File.Exists(file) ? File.ReadAllLines(file) : [];
                File.WriteAllLines(file, old.Prepend(query.Text).Distinct().Take(60));
                RefreshHistory();
            }
            RefreshHistory();
            shortcuts.SelectionChanged += (_, _) => { if (shortcuts.SelectedItem is string s) query.Text = s; };
            var sort = new ComboBox { ItemsSource = new[] { T("名称"), T("大小 ↓"), T("修改 ↓") }, SelectedIndex = 0 };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var c in new FrameworkElement[] { roots, skip, query, row, tools, status, results }) panel.Children.Add(c);
            row.Children.Add(shortcuts);
            row.Children.Add(sort);
            void ButtonIn(StackPanel target, string label, Action<Button> click)
            {
                var button = new Button { Content = label };
                button.Click += (_, _) => { try { click(button); } catch (Exception ex) { status.Text = ex.Message; } };
                target.Children.Add(button);
            }
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Title = T("索引搜索"), Content = new ScrollViewer { Content = panel }, PrimaryButtonText = T("显示结果"),
                IsPrimaryButtonEnabled = false, CloseButtonText = T("关闭") };
            async void Run()
            {
                if (!started || closed) return;
                pending?.Cancel();
                var request = pending = new();
                var token = request.Token;
                dialog.IsPrimaryButtonEnabled = false;
                results.ItemsSource = null;
                try
                {
                    await Task.Delay(160, token);
                    var plan = new NameQuery(query.Text);
                    string[] Paths(string value) => value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => Path.IsPathFullyQualified(p) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) :
                            throw new IOException(T("请输入完整路径"))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var scopes = Paths(roots.Text ?? "");
                    var excluded = Paths(skip.Text).Append(DataFolder).ToArray();
                    if (scopes.Length == 0) throw new IOException(T("请指定范围"));
                    int order = sort.SelectedIndex;
                    bool sizes = order == 1 || query.Text.Contains("size:", StringComparison.OrdinalIgnoreCase);
                    await gate.WaitAsync(token);
                    try
                    {
                        status.Text = T("正在更新索引…");
                        if (rebuild || catalogs.Count > 8)
                        {
                            ClearCatalogs();
                            rebuild = false;
                        }
                        var sources = scopes.Select(path =>
                        {
                            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path + "|" + string.Join('|', excluded))));
                            if (!catalogs.TryGetValue(key, out var cat))
                                catalogs[key] = cat = new(Path.Combine(DataFolder, key + ".sqlite"), path, excluded);
                            // Pause is a page-level state: catalogs created or rebuilt while
                            // paused must start paused instead of silently resuming indexing.
                            if (paused) cat.Running.Reset(); else cat.Running.Set();
                            return cat;
                        }).ToArray();
                        var progress = new Progress<int>(n => { if (!token.IsCancellationRequested && !closed) status.Text = F("已索引 {0:N0} 项", n); });
                        var items = await Task.Run(() =>
                        {
                            foreach (var cat in sources) cat.Update(token, ((IProgress<int>)progress).Report);
                            var found = sources.SelectMany(c => c.Find(plan.Matches, token, plan.Literal, sizes ? c.Totals(token) : null))
                                .DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Take(5000);
                            return (order switch { 1 => found.OrderByDescending(x => x.Bytes),
                                2 => found.OrderByDescending(x => x.Modified), _ => found.OrderBy(x => x.Name) }).ToArray();
                        }, token);
                        token.ThrowIfCancellationRequested();
                        results.ItemsSource = items;
                        status.Text = F("{0} 项 · 跳过 {1}", items.Length, sources.Sum(c => c.Skipped));
                        dialog.IsPrimaryButtonEnabled = true;
                    }
                    finally { gate.Release(); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { if (!closed && !token.IsCancellationRequested) status.Text = ex.Message; }
                finally { if (pending == request) pending = null; request.Dispose(); }
            }
            ButtonIn(row, T("收藏"), _ => Remember(savedFile));
            ButtonIn(row, T("清除历史"), _ => { File.Delete(historyFile); RefreshHistory(); });
            ButtonIn(tools, T("搜索"), _ => { started = true; Run(); });
            ButtonIn(tools, T("暂停"), b =>
            {
                paused = !paused;
                foreach (var cat in catalogs.Values) { if (paused) cat.Running.Reset(); else cat.Running.Set(); }
                b.Content = paused ? T("继续") : T("暂停");
            });
            ButtonIn(tools, T("重建"), _ => { rebuild = started = true; Run(); });
            ButtonIn(tools, T("当前位置"), _ => roots.Text = Model.Current);
            query.TextChanged += (_, _) => Run();
            sort.SelectionChanged += (_, _) => Run();
            roots.TextChanged += (_, _) => { started = false; pending?.Cancel(); dialog.IsPrimaryButtonEnabled = false; };
            skip.TextChanged += (_, _) => { started = false; pending?.Cancel(); dialog.IsPrimaryButtonEnabled = false; };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && results.ItemsSource is Entry[] entries)
            {
                Remember(historyFile);
                Model.Filter = query.Text;
                Model.ShowResults(entries, roots.Text);
            }
        }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally
        {
            closed = true;
            pending?.Cancel();
            await gate.WaitAsync();
            foreach (var cat in catalogs.Values) cat.Running.Set();
            if (!tabActive || !IsLoaded) ClearCatalogs();
            interacting = false;
            gate.Dispose();
        }
    }
}
