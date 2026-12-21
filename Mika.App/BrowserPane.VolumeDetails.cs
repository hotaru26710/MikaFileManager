using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Mika.Core;
using Windows.Foundation;

namespace Mika;

public sealed partial class BrowserPane
{
    readonly Dictionary<string, List<(DateTime Time, VolumeInfo Volume)>> volumeHistory = new();

    void RecordVolume(VolumeInfo volume)
    {
        if (!volume.Ready) { volumeHistory.Remove(volume.Root); return; }
        if (!volumeHistory.TryGetValue(volume.Root, out var history))
            volumeHistory[volume.Root] = history = [];
        var now = DateTime.UtcNow;
        if (history.Count > 0)
        {
            var last = history[^1];
            if (last.Volume.Total != volume.Total || last.Volume.Label != volume.Label || now <= last.Time)
                history.Clear();
            else if (now - last.Time < TimeSpan.FromSeconds(1)) history.RemoveAt(history.Count - 1);
        }
        history.Add((now, volume));
        if (history.Count > 120) history.RemoveAt(0);
    }

    async Task ShowVolumeDetails(Button card)
    {
        if (card.Content is not VolumeInfo { Ready: true } volume || interacting) return;
        interacting = true;
        var root = volume.Root;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(5);
        bool open = true;
        try
        {
            var brand = (Brush)Application.Current.Resources["MikaBrand"];
            var muted = (Brush)Application.Current.Resources["MikaMuted"];
            var available = (Brush)Application.Current.Resources["MikaPhoto"];
            var chart = new Canvas { Width = 400, Height = 192 };
            var view = new Viewbox { Child = chart, MaxHeight = 192, Stretch = Stretch.Uniform };
            var style = new ComboBox { ItemsSource = new[] { T("环形图"), T("饼图"), T("变化折线图") }, SelectedIndex = 0, MinWidth = 134 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(style, T("存储图表样式"));
            var format = new TextBlock { Foreground = muted, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            var top = new Grid();
            style.HorizontalAlignment = HorizontalAlignment.Right;
            top.Children.Add(format);
            top.Children.Add(style);
            var stats = new Grid { ColumnSpacing = 12 };
            TextBlock Stat(string name, Brush color)
            {
                var value = new TextBlock { FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                var block = new StackPanel { Spacing = 4 };
                block.Children.Add(new TextBlock { Text = name, FontSize = 13, Foreground = color });
                block.Children.Add(value);
                Grid.SetColumn(block, stats.ColumnDefinitions.Count);
                stats.ColumnDefinitions.Add(new ColumnDefinition());
                stats.Children.Add(block);
                return value;
            }
            var used = Stat(T("●  已用"), brand);
            var free = Stat(T("●  可用"), available);
            var total = Stat(T("总容量"), muted);
            var note = new TextBlock { FontSize = 12, Foreground = muted, TextWrapping = TextWrapping.Wrap };
            var content = new StackPanel { Spacing = 14, MaxWidth = 400, Children = { top, view, stats, note } };
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Title = volume.Title, Content = content, CloseButtonText = T("关闭") };

            void Place(FrameworkElement element, double x, double y)
            {
                Canvas.SetLeft(element, x);
                Canvas.SetTop(element, y);
                chart.Children.Add(element);
            }
            void Label(string text, double x, double y, double width, double size = 13) =>
                Place(new TextBlock { Text = text, Width = width, TextAlignment = TextAlignment.Center,
                    FontSize = size, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, x, y);

            void Render()
            {
                chart.Children.Clear();
                if (!volumeHistory.TryGetValue(root, out var history)) return;
                used.Text = VolumeInfo.Format(volume.Total - volume.Free);
                free.Text = VolumeInfo.Format(volume.Free);
                total.Text = VolumeInfo.Format(volume.Total);
                note.Text = F("更新于 {0:HH:mm:ss}   ·   每 5 秒刷新", history[^1].Time.ToLocalTime());
                if (style.SelectedIndex == 2)
                {
                    long min = history.Min(h => h.Volume.Free), max = history.Max(h => h.Volume.Free);
                    double span = Math.Max(1, (history[^1].Time - history[0].Time).TotalMilliseconds);
                    var line = new Polyline { Stroke = brand, StrokeThickness = 3, StrokeLineJoin = PenLineJoin.Round };
                    foreach (int y in new[] { 48, 97, 146 })
                        Place(new Line { X2 = 366, Stroke = muted, Opacity = .18 }, 17, y);
                    foreach (var h in history)
                    {
                        double x = 17 + 366 * (h.Time - history[0].Time).TotalMilliseconds / span;
                        double y = max == min ? 97 : 146 - 98d * (h.Volume.Free - min) / (max - min);
                        line.Points.Add(new Point(x, y));
                    }
                    chart.Children.Add(line);
                    var end = line.Points[line.Points.Count - 1];
                    Place(new Ellipse { Width = 10, Height = 10, Fill = brand }, end.X - 5, end.Y - 5);
                    long delta = volume.Free - history[0].Volume.Free;
                    Label(history.Count == 1 ? T("可用空间 · 等待下一次采样") :
                        T("可用空间") + $"   {(delta > 0 ? "+" : delta < 0 ? "−" : "")}{VolumeInfo.Format(Math.Abs(delta))}", 0, 4, 400, 16);
                    Label(history[0].Time.ToLocalTime().ToString("HH:mm:ss"), 0, 163, 74);
                    if (history.Count > 1) Label(history[^1].Time.ToLocalTime().ToString("HH:mm:ss"), 326, 163, 74);
                    note.Text = F("最低 {0}   ·   最高 {1}   ·   {2} 次采样", VolumeInfo.Format(min), VolumeInfo.Format(max), history.Count);
                }
                else
                {
                    bool ring = style.SelectedIndex == 0;
                    double radius = ring ? 76 : 87;
                    Place(new Ellipse { Width = 174, Height = 174, Fill = ring ? null : available,
                        Stroke = ring ? available : null, StrokeThickness = ring ? 22 : 0 }, 113, 9);
                    var points = new PointCollection();
                    if (!ring) points.Add(new(200, 96));
                    int steps = (int)Math.Ceiling(volume.Used * 180);
                    for (int i = 0; i <= steps && steps > 0; i++)
                    {
                        double a = Math.Tau * volume.Used * i / steps;
                        points.Add(new(200 + radius * Math.Sin(a), 96 - radius * Math.Cos(a)));
                    }
                    if (steps > 0)
                    {
                        if (ring) Place(new Polyline { Points = points, Stroke = brand, StrokeThickness = 22,
                            StrokeLineJoin = PenLineJoin.Round }, 0, 0);
                        else Place(new Polygon { Points = points, Fill = brand }, 0, 0);
                    }
                    if (ring)
                    {
                        Label($"{volume.Used:P0}", 125, 65, 150, 30);
                        Label(T("已用"), 125, 108, 150);
                    }
                    else note.Text = volume.Percent + "   ·   " + note.Text;
                }
            }
            async Task Refresh()
            {
                timer.Stop();
                var sample = await Task.Run(() => VolumeInfo.Read(root));
                if (!open) return;
                RecordVolume(sample);
                if (!sample.Ready)
                {
                    chart.Children.Clear();
                    used.Text = free.Text = total.Text = "—";
                    note.Text = sample.Summary;
                    style.IsEnabled = false;
                    return;
                }
                volume = sample;
                dialog.Title = volume.Title;
                Render();
                timer.Start();
            }
            style.SelectionChanged += (_, _) =>
            {
                if (!style.IsEnabled) return;
                Render();
                Motion.Reflow(view, 0, 14);
            };
            timer.Tick += async (_, _) => await Refresh();
            dialog.Opened += async (_, _) =>
            {
                Motion.Reflow(view, 0, 18);
                format.Text = await Task.Run(() =>
                {
                    try { return new DriveInfo(root).DriveFormat; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return T("格式未知"); }
                });
                if (open) await Refresh();
            };
            if (!volumeHistory.ContainsKey(root)) RecordVolume(volume);
            Render();
            await dialog.ShowAsync();
        }
        finally
        {
            open = false;
            timer.Stop();
            interacting = false;
            if (Model.InComputer) ReadCapacity(card, root, volumeGeneration);
        }
    }
}
