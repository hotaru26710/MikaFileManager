using Mika.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mika;

public sealed partial class BrowserPane
{
    async Task RenameMany(Entry[] selection)
    {
        var pattern = new TextBox { Header = T("名称模板"), Text = "{name}_{n}", MaxLength = 255 };
        var hint = new TextBlock { Text = T("{name} 原名　{n} 序号（001 起）　自动保留文件扩展名"),
            TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var find = new TextBox { Header = T("查找原名中的文字（可选，区分大小写）"), MaxLength = 255 };
        var replace = new TextBox { Header = T("替换为（留空删除）"), MaxLength = 255 };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(summary,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var preview = new ListView { Height = 160, SelectionMode = ListViewSelectionMode.None,
            DisplayMemberPath = nameof(RenameStep.Preview) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(preview, T("原名与新名称预览"));
        ScrollViewer.SetHorizontalScrollMode(preview, ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(preview, ScrollBarVisibility.Auto);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            Title = F("批量重命名 · {0} 项", selection.Length),
            Content = new StackPanel { Spacing = 8, Children = { pattern, hint, find, replace, summary, preview } },
            PrimaryButtonText = T("应用更名"), CloseButtonText = T("取消"), IsPrimaryButtonEnabled = false
        };
        RenameStep[] plan = [];
        CancellationTokenSource? pending = null;
        async void Update(object? sender, TextChangedEventArgs? args)
        {
            pending?.Cancel();
            using var request = new CancellationTokenSource();
            pending = request;
            var token = request.Token;
            dialog.IsPrimaryButtonEnabled = false;
            preview.ItemsSource = null;
            summary.Text = T("正在检查名称…");
            try
            {
                await Task.Delay(160, token);
                var inputs = (pattern.Text, find.Text, replace.Text);
                var result = await Task.Run(() => BatchRename.Plan(selection, inputs.Item1, inputs.Item2, inputs.Item3, token), token);
                token.ThrowIfCancellationRequested();
                plan = result;
                preview.ItemsSource = plan;
                int count = plan.Count(s => s.Changed);
                summary.Text = count == 0 ? T("名称没有变化") : F("预览 · 将更名 {0} 项，冲突时停止", count);
                dialog.IsPrimaryButtonEnabled = count > 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { if (!token.IsCancellationRequested) summary.Text = error.Message; }
            finally { if (pending == request) pending = null; }
        }
        pattern.TextChanged += Update;
        find.TextChanged += Update;
        replace.TextChanged += Update;
        Update(null, null);
        ContentDialogResult answer;
        try { answer = await dialog.ShowAsync(); }
        finally { pending?.Cancel(); }
        if (answer != ContentDialogResult.Primary) return;
        // ModifyAsync reloads the directory once, including after partial failure.
        // Avoid queuing two size scans per rename from our own watcher.
        StopUsage();
        var edits = plan.Where(s => s.Changed).Select(s => (s.Source.Path, s.Target)).ToArray();
        if (await Model.ModifyAsync(() => TrackEdit(T("批量重命名"), edits, () => Task.Run(() => BatchRename.Apply(plan)))))
            Model.Status = F("已重命名 {0} 项", plan.Count(s => s.Changed));
        else if (changes == null && preferences.AutoSize) ResetUsage();
    }
}
