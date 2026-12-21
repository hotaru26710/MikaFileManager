using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class MainWindow
{
    async void Compare(Session session)
    {
        var pane = session.Active;
        try
        {
            var left = session.Left.Model.Current;
            var right = session.Right!.Model.Current;
            if (!Path.IsPathFullyQualified(left) || !Path.IsPathFullyQualified(right)) throw new IOException(T("请先在两栏中打开要比较的文件夹。"));
            var options = new StackPanel { Spacing = 6 };
            var hash = new CheckBox { Content = T("使用 SHA-256 比较同大小文件") };
            var direction = new ComboBox { ItemsSource = new[] { T("左 → 右"), T("右 → 左") }, SelectedIndex = 0 };
            var filter = new ComboBox { ItemsSource = new[] { T("全部"), T("仅左侧"), T("仅右侧"), T("大小不同"), T("时间不同"), T("内容不同"), T("类型冲突") }, SelectedIndex = 0 };
            var summary = new TextBlock { Text = $"{T("左")}: {left}\n{T("右")}: {right}", TextWrapping = TextWrapping.Wrap };
            var rows = new ListView { Height = 240, SelectionMode = ListViewSelectionMode.Multiple };
            var start = new Button { Content = T("递归对比") };
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var child in new FrameworkElement[] { start, direction, filter }) controls.Children.Add(child);
            foreach (var child in new FrameworkElement[] { summary, hash, controls, rows }) options.Children.Add(child);
            var dialog = new ContentDialog { Title = T("目录对比 · 前两栏"), XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Content = options, PrimaryButtonText = T("查看复制计划"), CloseButtonText = T("关闭"), IsPrimaryButtonEnabled = false };
            using var cancel = new CancellationTokenSource();
            var token = cancel.Token;
            Difference[] differences = [];
            void Filter() => rows.ItemsSource = differences.Where(d => filter.SelectedIndex == 0 || T(d.Reason) == (string)filter.SelectedItem).ToArray();
            filter.SelectionChanged += (_, _) => Filter();
            void UpdateAction()
            {
                dialog.IsPrimaryButtonEnabled = rows.SelectedItems.Count > 0;
                dialog.PrimaryButtonText = T(rows.SelectedItems.Cast<Difference>().Any(d =>
                    d.Left != null && d.Right != null) ? "查看复制计划" : "复制");
            }
            rows.SelectionChanged += (_, _) => UpdateAction();
            start.Click += async (_, _) =>
            {
                start.IsEnabled = hash.IsEnabled = false;
                differences = [];
                Filter();
                start.Content = T("计算中…");
                try
                {
                    bool verify = hash.IsChecked == true;
                    differences = await Task.Run(() => DirectoryComparison.Compare(left, right, verify, token), token);
                    if (!token.IsCancellationRequested)
                    {
                        Filter();
                        summary.Text = $"{T("左")}: {left}\n{T("右")}: {right}\n{F("{0} 项差异", differences.Length)}";
                    }
                }
                catch (Exception ex) { if (!token.IsCancellationRequested) summary.Text = ex.Message; }
                finally { start.IsEnabled = hash.IsEnabled = true; start.Content = T("递归对比"); }
            };
            var answer = await dialog.ShowAsync();
            cancel.Cancel();
            if (answer != ContentDialogResult.Primary) return;
            bool reverse = direction.SelectedIndex == 1;
            var destination = reverse ? left : right;
            var selection = rows.SelectedItems.Cast<Difference>().ToArray();
            var policy = settings.NameConflict;
            var plan = await Task.Run(() => DirectoryComparison.Plan(selection, destination, reverse, policy));
            var replacements = plan.Where(item => item.Conflict == Conflict.Replace).ToArray();
            if (replacements.Length > 0)
            {
                var confirm = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                    Title = F("复制 {0} 个文件，覆盖其中 {1} 个？", plan.Length, replacements.Length),
                    PrimaryButtonText = T("确认复制"), CloseButtonText = T("取消"),
                    DefaultButton = ContentDialogButton.Close, Content = new ListView { MaxHeight = 280,
                        ItemsSource = replacements.Select(p => Path.Combine(p.Destination, Path.GetFileName(p.Source))).ToArray() } };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            }
            await Task.Run(() =>
            {
                foreach (var path in plan.Where(p => p.Conflict != Conflict.Replace)
                    .Select(p => p.Destination).Distinct(StringComparer.Ordinal))
                {
                    var folder = new DirectoryInfo(path);
                    while (!folder.Exists) folder = folder.Parent ?? throw new DirectoryNotFoundException();
                    TreeScan.CheckDirectory(folder.FullName);
                    Directory.CreateDirectory(path);
                }
            });
            _ = pane.QueueJobs(plan.Select(spec => new TransferJob(spec)).ToArray());
        }
        catch (Exception ex) { pane.Model.Error = ex.Message; }
    }
}
