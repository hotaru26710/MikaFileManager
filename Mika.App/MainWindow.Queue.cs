using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Input;
using Mika.Core;
using System.Diagnostics;
using Windows.Foundation;

namespace Mika;

public sealed partial class MainWindow
{
    sealed record TaskRow(Button Action, TextBlock Label, ProgressBar Bar);

    readonly Dictionary<Grid, TaskRow> taskRows = [];
    readonly Dictionary<TransferJob, long> sampledBytes = [];
    readonly DispatcherTimer sample = new() { Interval = TimeSpan.FromMilliseconds(250) };
    TransferJob? noticeJob;
    readonly double[] rates = new double[48];
    long lastSample;
    bool expanded;

    void InitializeQueue()
    {
        Motion.Fades(TransferNotice);
        BrowserPane.Jobs.CollectionChanged += QueueChanged;
        BrowserPane.TransferAttention += NotifyActiveWindow;
        BrowserPane.QueueResumed += ResumeSampling;
        Closed += (_, _) =>
        {
            BrowserPane.Jobs.CollectionChanged -= QueueChanged;
            sample.Stop();
            BrowserPane.TransferAttention -= NotifyActiveWindow;
            BrowserPane.QueueResumed -= ResumeSampling;
        };
        sample.Tick += (_, _) => RefreshQueue();
        ParallelCount.SelectedIndex = settings.TransferConcurrency - 1;
        ParallelCount.SelectionChanged += SetQueueConcurrency;
        Root.SizeChanged += (_, _) => { if (expanded) ResizeQueue(); };
    }

    void ResumeSampling()
    {
        if (noticeJob?.State is "运行" or "排队") HideNotice();
        RefreshPendingCount();
        if (BrowserPane.Jobs.Count == 0 || sample.IsEnabled) return;
        Array.Clear(rates);
        lastSample = Stopwatch.GetTimestamp();
        if (Bubble.Visibility != Visibility.Visible)
        {
            Bubble.Visibility = Visibility.Visible;
            Animate(Bubble, "Width", 52, 1);
            Animate(Bubble, "Height", 52, 1);
            UpdateSearchOrb();
        }
        sample.Start();
    }

    void QueueChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (TransferJob job in e.OldItems)
            {
                sampledBytes.Remove(job);
                if (job == noticeJob) HideNotice();
            }
        if (BrowserPane.Jobs.Count == 0)
        {
            RefreshPendingCount();
            DispatcherQueue.TryEnqueue(() => RefreshQueue());
        }
        else ResumeSampling();
    }

    static readonly Windows.UI.ViewManagement.UISettings queueMotion = new();

    static void Animate(DependencyObject target, string property, double end, double? start = null)
    {
        if (!queueMotion.AnimationsEnabled)
        {
            if (target is TranslateTransform translate)
            {
                if (property == "X") translate.X = end;
                else translate.Y = end;
            }
            else if (target is FrameworkElement element)
            {
                if (property == "Width") element.Width = end;
                else if (property == "Height") element.Height = end;
                else element.Opacity = end;
            }
            return;
        }
        var animation = new DoubleAnimation
        {
            From = start, To = end, Duration = TimeSpan.FromMilliseconds(110),
            EnableDependentAnimation = true, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        new Storyboard { Children = { animation } }.Begin();
    }

    static void Slide(FrameworkElement element, double x, double y)
    {
        if (x != 0) Animate(element.RenderTransform, "X", 0, x);
        if (y != 0) Animate(element.RenderTransform, "Y", 0, y);
    }

    void TaskRowLoaded(object sender, RoutedEventArgs e)
    {
        var grid = (Grid)sender;
        var row = taskRows[grid] = new((Button)grid.FindName("TaskAction"),
            (TextBlock)grid.FindName("TaskLabel"), (ProgressBar)grid.FindName("TaskBar"));
        grid.DataContextChanged -= RowChanged;
        grid.DataContextChanged += RowChanged;
        if (grid.DataContext is TransferJob job) UpdateRow(row, job);
    }

    void RowChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (args.NewValue is TransferJob job && taskRows.TryGetValue((Grid)sender, out var row)) UpdateRow(row, job);
    }

    void TaskRowUnloaded(object sender, RoutedEventArgs e)
    {
        var grid = (Grid)sender;
        grid.DataContextChanged -= RowChanged;
        taskRows.Remove(grid);
    }

    void TaskClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TransferJob job }) return;
        if (job.State == "运行")
        {
            if (job.Running.IsSet) job.Running.Reset();
            else job.Running.Set();
            RefreshQueue();
        }
        else if (job.State != "排队")
        {
            CollapseQueue();
            ShowAttention(job);
        }
    }

    void CancelTask(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TransferJob job }) CurrentSession?.Active.RemoveJob(job);
    }

    void CloseQueue(object sender, RoutedEventArgs e) => CollapseQueue();
    void OpenQueueTap(object sender, TappedRoutedEventArgs e) => ExpandQueue();

    void ExpandQueue()
    {
        if (BrowserPane.Jobs.Count == 0 || expanded) return;
        expanded = true;
        TransferButton.Visibility = Visibility.Collapsed;
        Bubble.CornerRadius = new CornerRadius(12);
        BubbleGlyph.Visibility = Visibility.Collapsed;
        Details.Visibility = Visibility.Visible;
        HideNotice();
        JobRows.ItemsSource = BrowserPane.Jobs;
        RefreshQueue();
        UpdateSearchOrb();

        ResizeQueue();
    }

    void ResizeQueue()
    {
        Animate(Bubble, "Width", Math.Clamp(Root.ActualWidth - 32, 52, 392));
        Animate(Bubble, "Height", Math.Clamp(Root.ActualHeight - 84, 52, 320));
    }

    void CollapseQueue()
    {
        if (!expanded) return;
        expanded = false;
        Details.Visibility = Visibility.Collapsed;
        BubbleGlyph.Visibility = Visibility.Visible;
        Bubble.CornerRadius = new CornerRadius(26);
        TransferButton.Visibility = Visibility.Visible;
        JobRows.ItemsSource = null;
        Animate(Bubble, "Width", 52);
        Animate(Bubble, "Height", 52);
        UpdateSearchOrb();
    }

    static double Fraction(TransferJob job) => job.Total > 0 ? Math.Clamp((double)job.Bytes / job.Total, 0, 1) : 0;

    void RefreshQueue()
    {
        var jobs = BrowserPane.Jobs;
        if (jobs.Count == 0)
        {
            CollapseQueue();
            sample.Stop();
            Bubble.Visibility = Visibility.Collapsed;
            UpdateSearchOrb();
            return;
        }

        double bytes = 0, total = 0, transferred = 0;
        bool active = false;
        foreach (var job in jobs)
        {
            long current = Interlocked.Read(ref job.Bytes);
            total += Interlocked.Read(ref job.Total);
            transferred += current;
            if (job.State != "运行") continue;
            active = true;
            bytes += Math.Max(0, current - sampledBytes.GetValueOrDefault(job));
            sampledBytes[job] = current;
        }
        if (!active) sample.Stop();
        if (expanded)
            foreach (var (grid, row) in taskRows)
                if (grid.DataContext is TransferJob job) UpdateRow(row, job);
        double progress = total == 0 ? 0 : Math.Clamp(transferred / total, 0, 1);
        Ring.StrokeDashArray = new DoubleCollection { Math.PI * 43 / 3 * progress, 50 };
        BubbleProgress.StrokeDashArray = new DoubleCollection { Math.PI * 37 / 3 * progress, 50 };
        var now = Stopwatch.GetTimestamp();
        double rate = bytes / Math.Max(.001, Stopwatch.GetElapsedTime(lastSample, now).TotalSeconds);
        lastSample = now;
        Array.Copy(rates, 1, rates, 0, rates.Length - 1);
        rates[^1] = rate;
        Speed.Text = rate >= 1048576 ? $"{rate / 1048576:N1} MiB/s" : $"{rate / 1024:N1} KiB/s";
        if (!expanded) return;
        var points = new PointCollection();
        double peak = Math.Max(1, rates.Max());
        double step = Math.Max(0, ChartArea.ActualWidth - 14) / (rates.Length - 1);
        double height = Math.Max(0, ChartArea.ActualHeight - 16);
        for (int i = 0; i < rates.Length; i++)
            points.Add(new Point(1 + i * step, 2 + height * (1 - rates[i] / peak)));
        Chart.Points = points;
    }

    static void UpdateRow(TaskRow row, TransferJob job)
    {
        var name = Path.GetFileName(string.IsNullOrEmpty(job.Current) ? job.Spec.Source : job.Current);
        var state = job.State switch
        {
            "运行" when !job.Running.IsSet => T("已暂停"),
            "运行" => T(job.Spec.Move ? "移动中" : "传输中"),
            "等待选择" => T("同名项目"),
            "排队" => T("排队"),
            "失败" or "待确认恢复" when !job.CanRetry => T("检查传输"),
            "失败" => T("失败 · 重试"),
            _ => T("恢复")
        };
        row.Bar.Value = Fraction(job);
        row.Bar.IsIndeterminate = job.State == "运行" && job.Total == 0 && job.Running.IsSet;
        row.Label.Text = $"{state}  {(job.Total > 0 ? $"{Fraction(job):P0}  " : "")}{name}";
        row.Action.IsEnabled = job.State != "排队";
        ToolTipService.SetToolTip(row.Action, job.State == "失败" ? job.Errors.FirstOrDefault() :
            job.State == "运行" ? (job.Running.IsSet ? T("点击暂停") : T("点击继续")) : job.Spec.Source);
    }

    void NotifyActiveWindow(TransferJob job)
    {
        if (MikaApplication.WindowsOpen.LastOrDefault() == this) ShowAttention(job);
    }

    void ShowAttention(TransferJob job)
    {
        if ((noticeJob != null && noticeJob != job) || expanded || !BrowserPane.Jobs.Contains(job)) return;
        noticeJob = job;
        var spec = job.Spec;
        bool conflict = job.State == "等待选择";
        var title = conflict ? T("同名项目") : job.State == "失败" ? T("传输失败") : T("恢复传输");
        NoticeTitle.Text = $"{title} · {Path.GetFileName(spec.Source)}";
        var detail = $"{spec.Source}\n→ {spec.Destination}";
        if (job.Errors.FirstOrDefault() is { } error) detail = $"{error}\n{detail}";
        else if (!conflict && spec.Move) detail = T("移动可能已部分完成，请检查源目录和目标目录。") + "\n" + detail;
        if (!conflict && !job.CanRetry) detail = T("请核对源和目标后重新发起传输。") + "\n" + detail;
        NoticeDetail.Text = detail;
        ToolTipService.SetToolTip(NoticeDetail, detail);
        NoticeAction.Visibility = conflict || job.CanRetry ? Visibility.Visible : Visibility.Collapsed;
        NoticeAction.Content = T(conflict ? "保留两份" : spec.Move ? "重试移动" : "重试复制");
        NoticeBatch.IsChecked = false;
        NoticeBatch.Visibility = conflict && BrowserPane.CanApplyToBatch(job) ? Visibility.Visible : Visibility.Collapsed;
        NoticeSkip.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
        if (FeedbackToast.Visibility == Visibility.Visible) return;
        TransferNotice.Visibility = Visibility.Visible;
        Motion.Reflow(TransferNotice, -12, 0);
    }

    void HideNotice()
    {
        noticeJob = null;
        TransferNotice.Visibility = Visibility.Collapsed;
    }

    void DismissNotice(object sender, RoutedEventArgs e)
    {
        if (noticeJob != null) BrowserPane.DismissBatch(noticeJob);
        HideNotice();
    }

    void SkipNotice(object sender, RoutedEventArgs e)
    {
        if (noticeJob is not { } job || CurrentSession?.Active is not { } pane) return;
        HideNotice();
        pane.DecideConflict(job, Conflict.Skip, NoticeBatch.IsChecked == true);
        ShowNextConflict();
    }

    void HandleNotice(object sender, RoutedEventArgs e)
    {
        if (noticeJob is not { } job || CurrentSession?.Active is not { } pane) return;
        HideNotice();
        if (!BrowserPane.Jobs.Contains(job)) return;
        if (job.State == "等待选择")
        {
            pane.DecideConflict(job, Conflict.KeepBoth, NoticeBatch.IsChecked == true);
            ShowNextConflict();
            return;
        }
        var replacements = job.RetryJobs();
        if (replacements.Length == 0) return;
        _ = pane.QueueJobs(replacements);
        pane.RemoveJob(job);
    }

    void ShowNextConflict()
    {
        if (BrowserPane.Jobs.FirstOrDefault(j => j.State == "等待选择" && BrowserPane.PromptAllowed(j)) is { } next) ShowAttention(next);
    }
}
