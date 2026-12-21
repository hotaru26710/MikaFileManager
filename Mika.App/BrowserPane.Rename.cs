using Mika.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mika;

public sealed partial class BrowserPane
{
    CancellationTokenSource? renaming;

    async Task RenameMany(Entry[] selection)
    {
        var pattern = new TextBox { Header = T("名称模板"), Text = "{name}_{n}", MaxLength = 255 };
        var hint = new TextBlock { Text = T("{name} 原名　{n} 序号　保留扩展名"), FontSize = 12 };
        var find = new TextBox { Header = T("查找"), MaxLength = 255 };
        ToolTipService.SetToolTip(find, T("区分大小写，可留空"));
        var replace = new TextBox { Header = T("替换为"), MaxLength = 255, PlaceholderText = T("留空即删除") };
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
            PrimaryButtonText = T("重命名"), CloseButtonText = T("取消"), IsPrimaryButtonEnabled = false
        };
        using var lifetime = new CancellationTokenSource();
        var lifetimeToken = lifetime.Token;
        var capture = Task.Run(() => BatchRename.Capture(selection, lifetimeToken), lifetimeToken);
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
            summary.Text = T("检查中…");
            try
            {
                var debounce = Task.Delay(160, token);
                var batch = await capture;
                await debounce;
                token.ThrowIfCancellationRequested();
                var inputs = (pattern.Text, find.Text, replace.Text);
                var result = await Task.Run(() => batch.Preview(inputs.Item1, inputs.Item2, inputs.Item3, token), token);
                token.ThrowIfCancellationRequested();
                plan = result;
                preview.ItemsSource = plan;
                int count = plan.Count(s => s.Changed);
                summary.Text = count == 0 ? T("无变化") : F("将重命名 {0} 项", count);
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
        finally
        {
            pending?.Cancel();
            lifetime.Cancel();
        }
        if (answer == ContentDialogResult.Primary) await ApplyRenamePlan(plan);
    }

    async Task ApplyRenamePlan(RenameStep[] plan)
    {
        // ModifyAsync reloads the directory once, including after partial failure.
        // Avoid queuing two size scans per rename from our own watcher.
        StopUsage();
        int count = plan.Count(step => step.Changed);
        using var stop = new CancellationTokenSource();
        RenameResult? result = null;
        bool success = await Model.ModifyAsync(async () =>
        {
            renaming = stop;
            UpdateNavigation();
            try
            {
                Model.Status = F("正在重命名 {0} / {1} 项", 0, count);
                var progress = new Progress<int>(value =>
                {
                    if (renaming == stop) Model.Status = F("正在重命名 {0} / {1} 项", value, count);
                });
                result = await Task.Run(() => BatchRename.ApplyTracked(plan, progress, stop.Token));
                if (result.Completed > 0) Record(T("批量重命名"), result.History);
                if (result.Error != null) throw result.Error;
                if (result.Canceled && result.Completed == 0) stop.Token.ThrowIfCancellationRequested();
            }
            finally
            {
                renaming = null;
                UpdateNavigation();
            }
        }, stop.Token);
        if (result is { Completed: > 0 })
        {
            var paths = result.Completed == count ? plan : plan.Where(s => s.Changed).Take(result.Completed);
            RestoreListing(new(null, paths.Select(s => s.Target).ToHashSet(StringComparer.Ordinal)));
            if (success) Model.Status = result.Canceled
                ? F("已停止，已重命名 {0} 项", result.Completed) : F("已重命名 {0} 项", result.Completed);
        }
        if (!success && changes == null && preferences.AutoSize) ResetUsage();
    }
}
