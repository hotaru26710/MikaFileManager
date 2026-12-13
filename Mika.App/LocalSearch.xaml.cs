using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Mika.Core;
using Windows.System;

namespace Mika;

public sealed partial class LocalSearch : UserControl
{
    readonly string directory;
    readonly ILocalQueryModel model;
    readonly bool wholeDrive;
    readonly Microsoft.UI.Xaml.Media.Brush glow;
    readonly Windows.UI.ViewManagement.UISettings ui = new();
    CancellationTokenSource? pending;
    public event Action<Entry?>? Finished;

    public LocalSearch(string directory, string initial, bool natural, QueryEngine engine, Func<string,string> readKey)
    {
        this.directory = directory;
        model = engine == QueryEngine.Windows ? new WindowsQueryModel() : new CloudQuery(engine, readKey);
        wholeDrive = Path.GetPathRoot(directory) == directory;
        InitializeComponent();
        glow = Outline.BorderBrush;
        ScopeLabel.Text = wholeDrive ? $"整个本地磁盘 {directory} · 递归扫描可能耗时，Esc 可取消" :
            $"范围 · {directory} 及子目录";
        Natural.IsChecked = natural;
        ChangeMode(this, new RoutedEventArgs());
        if (!natural) Query.Text = initial;
    }

    void Reveal(object sender, RoutedEventArgs args)
    {
        Query.Focus(FocusState.Programmatic);
        if (Outline.BorderBrush != null && ui.AnimationsEnabled) Flow.Begin();
        if (!ui.AnimationsEnabled) return;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(this);
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(this, true);
        var compositor = visual.Compositor;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0, new System.Numerics.Vector3(0, -62, 0));
        slide.InsertKeyFrame(1, System.Numerics.Vector3.Zero, compositor.CreateCubicBezierEasingFunction(
            new(0.18f, 0.85f), new(0.25f, 1)));
        slide.Duration = TimeSpan.FromMilliseconds(290);
        visual.StartAnimation("Translation", slide);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1);
        fade.Duration = TimeSpan.FromMilliseconds(180);
        visual.StartAnimation("Opacity", fade);
    }

    void SearchKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) { args.Handled = true; Dismiss(); }
    }

    void CloseSearch(object sender, RoutedEventArgs args) => Dismiss();
    void SelectResult(object sender, ItemClickEventArgs args) => Dismiss((Entry)args.ClickedItem);
    internal void Dismiss(Entry? selected = null)
    {
        pending?.Cancel();
        Flow.Stop();
        Finished?.Invoke(selected);
        Finished = null;
    }

    FileQuery? plan;
    bool ReadOnlyQuery => Natural.IsChecked == true;

    void ChangeMode(object sender, RoutedEventArgs args)
    {
        bool color = ReadOnlyQuery && !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        Outline.BorderBrush = color ? glow : null;
        if (color && ui.AnimationsEnabled && IsLoaded) Flow.Begin();
        else Flow.Stop();
        Privacy.Text = !ReadOnlyQuery ? "仅本地搜索 · 点击结果定位文件" :
            model is CloudQuery ? $"{model.Label} · 预览会发送输入文字，可能计费。请勿输入隐私信息。" :
            "Windows 本机 AI · 无需密钥，不可用时使用规则模式（非 AI）";
        Query.PlaceholderText = ReadOnlyQuery ? "文件名包含“海岸”的 PDF" : "文件名或扩展名";
        ClearPlan();
    }

    void ResetResults(TextBox sender, TextBoxTextChangingEventArgs args) => ClearPlan();

    void ClearPlan()
    {
        plan = null;
        Run.Content = ReadOnlyQuery ? "预览条件" : wholeDrive ? "搜索整盘" : "搜索";
        Matches.ItemsSource = null;
        Matches.Visibility = Visibility.Collapsed;
        Summary.Text = ReadOnlyQuery ? "请先核对条件，确认后最多显示 200 项。" : "只读搜索 · 跳过链接和系统项，最多显示 200 条。";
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
        if (word.Length == 0) { Summary.Text = "请输入文件名或扩展名。"; return; }
        using var source = new CancellationTokenSource();
        pending = source;
        CancelButton.Focus(FocusState.Programmatic);
        Natural.IsEnabled = Query.IsEnabled = Run.IsEnabled = false;
        Matches.ItemsSource = null;
        Summary.Text = "正在搜索，关闭可取消…";
        try
        {
            if (ReadOnlyQuery && plan == null)
            {
                Summary.Text = "正在本机解析条件…";
                plan = await FileQuery.PlanAsync(word, model, source.Token);
                Summary.Text = plan.Preview;
                Run.Content = wholeDrive ? "确认整盘查询" : "确认查询";
                return;
            }
            var confirmed = plan;
            Func<Entry, bool> matches = confirmed != null ? confirmed.Matches :
                e => e.Name.Contains(word, StringComparison.OrdinalIgnoreCase);
            var page = await Task.Run(() => LocalFiles.Search(directory, matches, source.Token));
            if (source.IsCancellationRequested) return;
            Matches.ItemsSource = page.Items;
            Matches.Visibility = page.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Summary.Text = (confirmed == null ? "" : confirmed.Preview + "\n") +
                (page.Truncated ? "仅展示前 200 项" : $"找到 {page.Items.Count} 个文件") +
                (page.Skipped > 0 ? $" · 跳过 {page.Skipped} 项" : "");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { Summary.Text = "已取消"; }
        catch (Exception ex) { Summary.Text = ex.Message; }
        finally
        {
            pending = null;
            Natural.IsEnabled = Query.IsEnabled = Run.IsEnabled = true;
            if (!source.IsCancellationRequested) Query.Focus(FocusState.Programmatic);
        }
    }
}
