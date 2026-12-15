using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Mika.Core;
using System.Diagnostics;
using Windows.Foundation;

namespace Mika;

public sealed partial class MainWindow
{
    sealed class TaskRow
    {
        internal readonly Grid View = new() { Height = 62, VerticalAlignment = VerticalAlignment.Top, RenderTransform = new TranslateTransform() };
        internal readonly TextBlock Label = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        internal readonly ProgressBar Bar = new() { Maximum = 1 };
        internal readonly Button Action = new() { HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 42, 4) };
        internal readonly Button Cancel = new() { Content = "×", HorizontalAlignment = HorizontalAlignment.Right };
        internal long Bytes;
        internal int Index = -1;
        internal TaskRow()
        {
            Action.Content = new StackPanel { Spacing = 5, Children = { Label, Bar } };
            View.Children.Add(Action);
            View.Children.Add(Cancel);
            ToolTipService.SetToolTip(Cancel, T("取消或移除任务"));
        }
    }

    readonly Dictionary<TransferJob, TaskRow> taskRows = [];
    readonly DispatcherTimer sample = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer leave = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly double[] rates = new double[48];
    long lastSample;
    bool expanded, recovering;
    int closingRows;

    void InitializeQueue()
    {
        BrowserPane.Jobs.CollectionChanged += QueueChanged;
        Closed += (_, _) =>
        {
            BrowserPane.Jobs.CollectionChanged -= QueueChanged;
            sample.Stop();
            leave.Stop();
        };
        sample.Tick += (_, _) => RefreshQueue();
        ParallelCount.SelectionChanged += (_, _) => CurrentSession?.Active.SetConcurrency(ParallelCount.SelectedIndex + 1);
        Bubble.PointerEntered += (_, _) => leave.Stop();
        Bubble.PointerExited += (_, _) => { if (expanded && !recovering) leave.Start(); };
        leave.Tick += (_, _) => CollapseQueue();
        Root.SizeChanged += (_, _) => { if (expanded) ResizeQueue(); };
    }

    void QueueChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (BrowserPane.Jobs.Count > 0 && !sample.IsEnabled)
        {
            Array.Clear(rates);
            lastSample = Stopwatch.GetTimestamp();
            Bubble.Visibility = Visibility.Visible;
            Animate(Bubble, "Width", 52, 1);
            Animate(Bubble, "Height", 52, 1);
            sample.Start();
        }
        if (e.OldItems != null)
            foreach (TransferJob job in e.OldItems)
                if (taskRows.Remove(job, out var row)) ExitRow(row);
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
            From = start, To = end, Duration = TimeSpan.FromMilliseconds(160),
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

    async void ExitRow(TaskRow row)
    {
        closingRows++;
        row.View.IsHitTestVisible = false;
        if (expanded)
        {
            Animate(row.View.RenderTransform, "X", Bubble.ActualWidth);
            if (queueMotion.AnimationsEnabled) await Task.Delay(160);
        }
        JobRows.Children.Remove(row.View);
        closingRows--;
    }

    void OpenQueue(object sender, RoutedEventArgs e) => ExpandQueue();

    void ExpandQueue()
    {
        if (BrowserPane.Jobs.Count == 0 || expanded) return;
        expanded = true;
        TransferButton.Visibility = Visibility.Collapsed;
        Details.Visibility = Visibility.Visible;
        Animate(Shade, "Opacity", 1);

        ResizeQueue();
    }

    void ResizeQueue()
    {
        Animate(Bubble, "Width", Math.Clamp(Root.ActualWidth - 32, 52, 392));
        Animate(Bubble, "Height", Math.Clamp(Root.ActualHeight - 84, 52, 320));
    }

    void CollapseQueue()
    {
        leave.Stop();
        if (!expanded) return;
        expanded = false;
        Details.Visibility = Visibility.Collapsed;
        TransferButton.Visibility = Visibility.Visible;
        Animate(Shade, "Opacity", 0);
        Animate(Bubble, "Width", 52);
        Animate(Bubble, "Height", 52);
    }

    static double Fraction(TransferJob job) => job.Total > 0 ? Math.Clamp((double)job.Bytes / job.Total, 0, 1) : 0;

    void RefreshQueue()
    {
        var jobs = BrowserPane.Jobs;
        if (jobs.Count == 0)
        {
            if (closingRows != 0) return;
            CollapseQueue();
            sample.Stop();
            Bubble.Visibility = Visibility.Collapsed;
            return;
        }

        double bytes = 0;
        var sorted = jobs.OrderByDescending(Fraction).Where(taskRows.ContainsKey)
            .Concat(jobs.Where(j => !taskRows.ContainsKey(j))).ToArray();
        JobRows.Height = sorted.Length * 62;
        for (int i = 0; i < sorted.Length; i++)
        {
            var job = sorted[i];
            if (!taskRows.TryGetValue(job, out var row))
            {
                row = new TaskRow { Bytes = job.Bytes };
                taskRows.Add(job, row);
                JobRows.Children.Add(row.View);
                row.Action.Click += async (_, _) => await RetryOrPause(job);
                row.Cancel.Click += (_, _) => CurrentSession?.Active.RemoveJob(job);
                if (expanded) Slide(row.View, -Bubble.ActualWidth, 0);
            }
            if (row.Index != i)
            {
                row.View.Margin = new Thickness(0, i * 62, 0, 0);
                if (expanded && row.Index >= 0) Slide(row.View, 0, (row.Index - i) * 62);
                row.Index = i;
            }
            long current = job.Bytes;
            if (job.State == "运行") bytes += Math.Max(0, current - row.Bytes);
            row.Bytes = current;
            var name = Path.GetFileName(string.IsNullOrEmpty(job.Current) ? job.Spec.Source : job.Current);
            var state = job.State == "运行" ? job.Spec.Move ? T("移动中") : job.Running.IsSet ? T("传输中") : T("已暂停") :
                job.State == "排队" ? T("排队") : job.State == "失败" ? T("失败 · 重试") : T("恢复");
            row.Bar.Value = Fraction(job);
            row.Bar.Foreground = Ring.Stroke;
            row.Bar.IsIndeterminate = job.State == "运行" && job.Total == 0 && job.Running.IsSet;
            row.Label.Text = $"{state}  {(job.Total > 0 ? $"{Fraction(job):P0}  " : "")}{name}";
            row.Action.IsEnabled = job.State != "排队" && !(job.State == "运行" && job.Spec.Move);
            row.Cancel.IsEnabled = !(job.State == "运行" && job.Spec.Move);
            ToolTipService.SetToolTip(row.Action, job.State == "失败" ? string.Join("\n", job.Errors) :
                job.State == "运行" && !job.Spec.Move ? (job.Running.IsSet ? T("点击暂停") : T("点击继续")) : job.Spec.Source);
        }
        double total = jobs.Sum(j => (double)j.Total);
        double progress = total == 0 ? 0 : Math.Clamp(jobs.Sum(j => (double)j.Bytes) / total, 0, 1);
        Ring.StrokeDashArray = new DoubleCollection { Math.PI * 43 / 3 * progress, 50 };
        var now = Stopwatch.GetTimestamp();
        double rate = bytes / Stopwatch.GetElapsedTime(lastSample, now).TotalSeconds;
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

    async Task RetryOrPause(TransferJob job, string? failure = null)
    {
        if (recovering || CurrentSession?.Active is not { } pane || !BrowserPane.Jobs.Contains(job)) return;
        if (job.State == "运行")
        {
            if (!job.Spec.Move)
            {
                if (job.Running.IsSet) job.Running.Reset();
                else job.Running.Set();
            }
            return;
        }
        if (job.State == "排队") return;
        var spec = job.Spec;
        string? reason = !Path.Exists(spec.Source) ? T("找不到原文件或没有访问权限") :
            !Directory.Exists(spec.Destination) ? T("目标目录不存在或无法访问") :
            spec.Move ? T("移动可能已部分完成，请检查源目录和目标目录。") :
            spec.Resume == null ? T("没有可用的续传检查点，只能重新复制并保留同名文件。") : null;
        reason = failure ?? reason;
        if (reason != null)
        {
            recovering = true;
            leave.Stop();
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                    Title = T("无法直接续传"),
                    Content = $"{reason}\n{spec.Source}\n→ {spec.Destination}\n{(failure == null ? job.Errors.FirstOrDefault() : "")}",
                    PrimaryButtonText = spec.Move ? T("重试移动") : failure != null ? T("重新复制") : T("重试复制"),
                    SecondaryButtonText = T("移除任务"), CloseButtonText = T("稍后处理")
                };
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.None) return;
                if (result == ContentDialogResult.Secondary) { pane.RemoveJob(job); return; }
            }
            catch (Exception ex) { pane.Model.Error = ex.Message; return; }
            finally { recovering = false; leave.Start(); }
        }
        var retry = job.FailedFiles.Count > 0 ? job.FailedFiles.ToArray() : [spec];
        var replacements = retry.Select(file => new TransferJob(file with
        {
            Conflict = Conflict.KeepBoth, Resume = failure == null ? file.Resume : null
        })).ToArray();
        var completion = Task.WhenAll(replacements.Select(pane.QueueJob));
        pane.RemoveJob(job);
        await completion;
        if (failure == null && replacements.FirstOrDefault(j => j.State == "失败") is { } failed)
            await RetryOrPause(failed, failed.Errors.FirstOrDefault() ?? T("无法继续传输"));
    }
}
