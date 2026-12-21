using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Mika.Core;
using Windows.UI;

namespace Mika;

public sealed partial class BrowserPane
{
    int volumeGeneration;

    void ShowLocation()
    {
        int generation = ++volumeGeneration;
        bool home = Model.InComputer;
        ComputerView.Visibility = Show(home);
        Sheet.Visibility = FilterBox.Visibility = DiskSearch.Visibility = Show(!home);
        GlobalBox.Visibility = GlobalButton.Visibility = Show(home);
        if (!home) return;
        ClosePreview();
        if (FolderGrid.Children.Count == 0)
        {
            Add(FolderGrid, "桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            Add(FolderGrid, "下载", DownloadsPath());
            Add(FolderGrid, "音乐", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
            Add(FolderGrid, "文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            Add(FolderGrid, "图片", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            Add(FolderGrid, "视频", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        }
        var roots = Directory.GetLogicalDrives();
        if (!roots.SequenceEqual(Drives.Children.OfType<Button>().Select(b => (string)b.Tag)))
        {
            Drives.Children.Clear();
            foreach (var root in roots) Add(Drives, root, root);
        }
        VolumeCount.Text = F("{0} 个驱动器", roots.Length);
        var existing = VolumeGrid.Children.OfType<Button>().ToArray();
        if (roots.SequenceEqual(existing.Select(card => ((VolumeInfo)card.Content).Root)))
        {
            foreach (var card in existing) ReadCapacity(card, ((VolumeInfo)card.Content).Root, generation);
            return;
        }
        VolumeGrid.Children.Clear();
        foreach (string root in roots)
        {
            var volume = new VolumeInfo(root, T("驱动器"), 0, 0, T("正在读取容量…"));
            var card = new Button
            {
                Content = volume, ContentTemplate = (DataTemplate)Root.Resources["VolumeTemplate"],
                Style = (Style)Root.Resources["Place"], Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(10), IsEnabled = false
            };
            card.Click += async (_, _) => await Model.Navigate(root);
            var menu = Motion.Menu();
            var details = new MenuFlyoutItem { Text = T("驱动器详情"), Icon = new FontIcon { Glyph = "\uE9D2" } };
            details.Click += async (_, _) => await ShowVolumeDetails(card);
            menu.Items.Add(details);
            card.ContextFlyout = menu;
            VolumeGrid.Children.Add(card);
            ReadCapacity(card, root, generation);
        }
        ArrangeVolumes(rebuild: true);
    }

    async void ReadCapacity(Button card, string root, int generation)
    {
        var volume = await Task.Run(() => VolumeInfo.Read(root));
        if (generation != volumeGeneration || !Model.InComputer) return;
        RecordVolume(volume);
        if (card.Content is VolumeInfo prior && prior.Summary == volume.Summary
            && prior.Title == volume.Title && prior.Percent == volume.Percent && prior.Ready == volume.Ready) return;
        card.Content = volume;
        card.IsEnabled = volume.Ready;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, volume.Accessible);
        ToolTipService.SetToolTip(card, !volume.Ready ? volume.Summary : volume.Title);
    }

    void VolumeGridChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width != args.PreviousSize.Width) ArrangeVolumes();
    }

    void ArrangeVolumes(bool rebuild = false)
    {
        double width = VolumeGrid.ActualWidth;
        Arrange(VolumeGrid, width >= 1080 ? 3 : width >= 656 ? 2 : 1);
        Arrange(FolderGrid, width >= 600 ? 4 : width >= 280 ? 2 : 1);

        void Arrange(Grid grid, int columns)
        {
            int rows = (grid.Children.Count + columns - 1) / columns;
            bool changed = grid.ColumnDefinitions.Count != columns || grid.RowDefinitions.Count != rows;
            if (!changed && !rebuild) return;
            if (changed)
            {
                grid.ColumnDefinitions.Clear();
                grid.RowDefinitions.Clear();
                for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
                for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            for (int i = 0; i < grid.Children.Count; i++)
            {
                var card = (FrameworkElement)grid.Children[i];
                int row = i / columns, column = i % columns;
                if (!rebuild && card.IsLoaded && card.ActualWidth > 0)
                {
                    int dx = Math.Sign(Grid.GetColumn(card) - column);
                    int dy = Math.Sign(Grid.GetRow(card) - row);
                    if (dx != 0 || dy != 0) Motion.Reflow(card, dx * 16, dy * 16);
                }
                Grid.SetRow(card, row);
                Grid.SetColumn(card, column);
            }
        }
    }

    void MeterChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (args.NewValue is not VolumeInfo volume || sender is not ProgressBar bar) return;
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        // Follow the blue → violet → red spectrum. Near capacity the entire bar turns red.
        static Color Shade(double amount)
        {
            double t = Math.Clamp(amount, 0, 1);
            return Color.FromArgb(255, (byte)(27 + 201 * t), (byte)(120 - 66 * t), (byte)(235 - 176 * t));
        }
        var gradient = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
        gradient.GradientStops.Add(new GradientStop { Offset = 0, Color = Shade(0) });
        gradient.GradientStops.Add(new GradientStop { Offset = volume.GradientEnd, Color = Shade(volume.Redness) });
        bar.Foreground = gradient;
    }
}
