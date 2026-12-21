using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class PropertyPanel : UserControl
{
    readonly Entry[] rows;
    static readonly SemaphoreSlim scans = new(2);
    CancellationTokenSource? pending;
    bool closed;
    internal event Action? Dismissed, CopyRequested, AdvancedRequested;

    internal PropertyPanel(Entry[] items)
    {
        rows = items;
        InitializeComponent();
        Title.Text = rows.Length == 1 ? rows[0].Name : F("{0:N0} 个项目", rows.Length);
        if (Title.Text.Length == 0) Title.Text = rows[0].Path;
        ToolTipService.SetToolTip(Title, Title.Text);
        if (rows.Length != 1) Advanced.Visibility = Visibility.Collapsed;
        Unloaded += (_, _) => Stop();
    }

    internal void Stop()
    {
        closed = true;
        pending?.Cancel();
    }

    void Close(object sender, RoutedEventArgs args) => Dismissed?.Invoke();
    void Copy(object sender, RoutedEventArgs args) => CopyRequested?.Invoke();
    void ShowAdvanced(object sender, RoutedEventArgs args) => AdvancedRequested?.Invoke();

    void Field(Grid grid, string name, string value)
    {
        int index = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var label = new TextBlock { Text = name, Style = (Style)Resources["FieldName"] };
        var text = new TextBlock { Text = value, FontSize = 13, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        Grid.SetRow(label, index);
        Grid.SetRow(text, index);
        Grid.SetColumn(text, 1);
        grid.Children.Add(label);
        grid.Children.Add(text);
        grid.Visibility = Visibility.Visible;
    }

    void Message(string text)
    {
        Feedback.Text = text;
        Feedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    static string Size(long bytes) => bytes < 1024 ? $"{bytes:N0} B" : $"{VolumeInfo.Format(bytes)} ({bytes:N0} B)";

    void RenderSizes(long bytes, long allocation)
    {
        Field(Sizes, T("大小"), Size(bytes));
        Field(Sizes, T("占用空间"), Size(allocation));
    }

    internal async Task LoadAsync()
    {
        if (rows.Length > 1)
        {
            int folders = rows.Count(item => item.Folder);
            Field(Fields, T("已选项目"), F("{0:N0} 个文件 · {1:N0} 个文件夹", rows.Length - folders, folders));
            if (folders == 0) await MeasureAsync();
            else Calculate.Visibility = Visibility.Visible;
            return;
        }

        var path = rows[0].Path;
        Field(Fields, T("完整路径"), path);
        Message(T("正在加载…"));
        using var request = pending = new();
        try
        {
            if (Path.GetPathRoot(path) == path)
            {
                var drive = await Task.Run(() => VolumeInfo.Read(path), request.Token);
                if (closed) return;
                Field(Fields, T("类型"), drive.Label);
                Message(drive.Summary);
                return;
            }
            var info = await Task.Run(() => FolderUsage.Details(path), request.Token);
            if (closed) return;
            Message("");
            Field(Fields, T("类型"), (rows[0] with { Folder = info.Folder }).DisplayKind);
            if (!info.Folder && !info.Restricted)
            {
                Field(Fields, T("大小"), Size(info.Bytes));
                Field(Fields, T("占用空间"), Size(info.Allocation));
                if (info.Links > 1) Field(Fields, T("硬链接"), info.Links.ToString("N0"));
            }
            Field(Fields, T("创建日期"), info.Created.ToString("G"));
            Field(Fields, T("修改日期"), info.Modified.ToString("G"));
            Field(Fields, T("访问日期"), info.Accessed.ToString("G"));
            var flags = new List<string>();
            if (info.Attributes.HasFlag(FileAttributes.ReadOnly)) flags.Add(T("只读"));
            if (info.Attributes.HasFlag(FileAttributes.Hidden)) flags.Add(T("隐藏"));
            if (info.Attributes.HasFlag(FileAttributes.System)) flags.Add(T("系统"));
            if (flags.Count > 0) Field(Fields, T("属性"), string.Join(" · ", flags));
            if (info.Restricted) Message(T("链接或云占位符，未读取内容。"));
            else if (info.Folder) Calculate.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) Message(ex.Message); }
        finally { pending = null; }
    }

    async void MeasureContents(object sender, RoutedEventArgs args)
    {
        if (pending != null) { pending.Cancel(); return; }
        await MeasureAsync();
    }

    async Task MeasureAsync()
    {
        using var request = pending = new();
        var token = request.Token;
        Sizes.Children.Clear();
        Sizes.RowDefinitions.Clear();
        Sizes.Visibility = Visibility.Collapsed;
        Calculate.Visibility = Visibility.Visible;
        CalculateLabel.Text = T("取消");
        Message(T("正在统计…"));
        try
        {
            await scans.WaitAsync(token);
            SelectionUsage totals;
            try { totals = await Task.Run(() => FolderUsage.Measure(rows.Select(e => e.Path).ToArray(), token), token); }
            finally { scans.Release(); }
            token.ThrowIfCancellationRequested();
            if (closed) return;
            if (rows.Any(row => row.Folder))
                Field(Sizes, T("内容"), F("{0:N0} 个文件 · {1:N0} 个子目录", totals.Files, totals.Directories));
            RenderSizes(totals.Bytes, totals.Allocation);
            Message(totals.Skipped == 0 ? "" : F("统计不完整，已跳过 {0:N0} 项。", totals.Skipped));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { if (!closed) Message(T("已取消")); }
        catch (Exception ex) { if (!closed) Message(ex.Message); }
        finally
        {
            pending = null;
            if (!closed) CalculateLabel.Text = T("重新统计");
        }
    }
}
