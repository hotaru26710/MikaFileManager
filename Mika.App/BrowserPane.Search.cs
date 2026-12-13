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

    void NativeSearch(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        Search(sender, e);
    }

    async void AdvancedSearch(object sender, RoutedEventArgs args)
    {
        if (InUse) return;
        interacting = true;
        var gate = new SemaphoreSlim(1);
        CancellationTokenSource? pending = null;
        bool started = false, closed = false, rebuild = false;
        try
        {
            Directory.CreateDirectory(DataFolder);
            var historyFile = Path.Combine(DataFolder, "history.txt");
            var savedFile = Path.Combine(DataFolder, "saved.txt");
            var panel = new StackPanel { Spacing = 8 };
            var roots = new TextBox { Header = "搜索范围（分号分隔）", Text = Path.GetPathRoot(Model.Current) };
            var skip = new TextBox { Header = "排除目录（完整路径，分号分隔）" };
            var query = new TextBox { MaxLength = 1024, Header = "条件 · name:*.zip size:>1MB py:wj fuzzy:abc regex:^a", Text = Model.Filter };
            var status = new TextBlock { Text = "开始后将文件名、路径和时间等明文缓存到本机 Mika 目录。", TextWrapping = TextWrapping.Wrap };
            var results = new ListView { Height = 180, DisplayMemberPath = "Path" };
            var shortcuts = new ComboBox { PlaceholderText = "收藏和历史", Width = 176 };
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
            var sort = new ComboBox { ItemsSource = new[] { "名称", "大小 ↓", "修改 ↓" }, SelectedIndex = 0 };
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
                Title = "索引搜索", Content = new ScrollViewer { Content = panel }, PrimaryButtonText = "显示结果",
                IsPrimaryButtonEnabled = false, CloseButtonText = "关闭" };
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
                            throw new IOException("请输入完整路径")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var scopes = Paths(roots.Text ?? "");
                    var excluded = Paths(skip.Text).Append(DataFolder).ToArray();
                    if (scopes.Length == 0) throw new IOException("请指定范围");
                    int order = sort.SelectedIndex;
                    bool sizes = order == 1 || query.Text.Contains("size:", StringComparison.OrdinalIgnoreCase);
                    await gate.WaitAsync(token);
                    try
                    {
                        status.Text = "正在更新索引…";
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
                            return cat;
                        }).ToArray();
                        var progress = new Progress<int>(n => { if (!token.IsCancellationRequested && !closed) status.Text = $"已索引 {n:N0} 项"; });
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
                        status.Text = $"{items.Length} 项（上限 5000）· 跳过 {sources.Sum(c => c.Skipped)} 项";
                        dialog.IsPrimaryButtonEnabled = true;
                    }
                    finally { gate.Release(); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { if (!closed && !token.IsCancellationRequested) status.Text = ex.Message; }
                finally { if (pending == request) pending = null; request.Dispose(); }
            }
            ButtonIn(row, "收藏", _ => Remember(savedFile));
            ButtonIn(row, "清历史", _ => { File.Delete(historyFile); RefreshHistory(); });
            ButtonIn(tools, "开始 / 刷新", _ => { started = true; Run(); });
            ButtonIn(tools, "暂停", b =>
            {
                bool pause = (string)b.Content == "暂停";
                foreach (var cat in catalogs.Values) { if (pause) cat.Running.Reset(); else cat.Running.Set(); }
                b.Content = pause ? "继续" : "暂停";
            });
            ButtonIn(tools, "重建", _ => { rebuild = started = true; Run(); });
            ButtonIn(tools, "当前位置", _ => roots.Text = Model.Current);
            query.TextChanged += (_, _) => Run();
            sort.SelectionChanged += (_, _) => Run();
            roots.TextChanged += (_, _) => { started = false; pending?.Cancel(); dialog.IsPrimaryButtonEnabled = false; };
            skip.TextChanged += (_, _) => { started = false; pending?.Cancel(); dialog.IsPrimaryButtonEnabled = false; };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && results.ItemsSource is Entry[] entries)
            {
                Remember(historyFile);
                Model.Filter = query.Text;
                Model.ShowResults(entries);
            }
        }
        catch (Exception ex) { Model.Status = ex.Message; }
        finally
        {
            closed = true;
            pending?.Cancel();
            await gate.WaitAsync();
            foreach (var cat in catalogs.Values) cat.Running.Set();
            if (!IsLoaded) ClearCatalogs();
            interacting = false;
            gate.Dispose();
        }
    }
}
