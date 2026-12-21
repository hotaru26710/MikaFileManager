using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Mika.Core;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.System;

namespace Mika;

public sealed partial class BrowserPane
{
    readonly ItemsPanelTemplate detailPanel;
    readonly DataTemplate detailTemplate;
    static readonly SemaphoreSlim thumbnailSlots = new(3);
    int viewMode;
    bool showExtensions = true;

    void UpdateDisplayName(Grid row)
    {
        if (row.DataContext is Entry entry && row.FindName("DisplayLabel") is TextBlock label)
            label.Text = entry.DisplayName(showExtensions);
    }

    void AddViewChoices(MenuFlyout menu)
    {
        foreach (var (mode, label, key) in new[] { (2, T("大图标"), 2), (1, T("中等图标"), 3), (0, T("详细信息"), 6) })
        {
            var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = viewMode == mode,
                KeyboardAcceleratorTextOverride = $"Ctrl+Shift+{key}" };
            item.Click += (_, _) => SetView(mode);
            menu.Items.Add(item);
        }
        var extensions = new ToggleMenuFlyoutItem { Text = T("显示文件扩展名"), IsChecked = showExtensions };
        ToolTipService.SetToolTip(extensions, T("关闭后隐藏常见文档、图片、影音和压缩包的扩展名。程序、脚本和未知类型始终显示。"));
        extensions.Click += (_, _) =>
        {
            showExtensions = extensions.IsChecked;
            UpdateVisibleNames();
        };
        menu.Items.Add(extensions);
        if (!Model.InBin && !Model.Searching) menu.Items.Add(HiddenChoice());
        AddGrouping(menu);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (column, label) in new[] { ("Name", T("名称")), ("Date", T("修改日期")), ("Kind", T("类型")) })
        {
            var item = new MenuFlyoutItem { Text = F("按{0}排序", label) };
            item.Click += async (_, _) => await Model.SortAsync(column);
            menu.Items.Add(item);
        }
    }

    void AddGrouping(MenuFlyout menu)
    {
        if (viewMode != 0 || Model.InComputer || Model.InBin || Model.Searching) return;
        var group = new MenuFlyoutSubItem { Text = T("分组方式") };
        var folder = Model.Current;
        foreach (var (column, label) in new (string?, string)[]
            { (null, T("不分组")), ("Date", T("修改日期")), ("Kind", T("类型")), ("Size", T("大小")) })
        {
            var option = new ToggleMenuFlyoutItem { Text = label, IsChecked = Model.GroupColumn == column };
            option.Click += async (_, _) =>
            {
                if (InUse || dragRows != null || Model.Current != folder) return;
                await Model.GroupAsync(column);
            };
            group.Items.Add(option);
        }
        menu.Items.Add(group);
    }

    void SelectGroup(object sender, RoutedEventArgs args)
    {
        if (InUse || sender is not Button { DataContext: Entry { HasGroupLabel: true } first }) return;
        var rows = Model.Entries;
        int start = Array.FindIndex(rows, row => ReferenceEquals(row, first));
        if (start < 0) return;
        int end = start + 1;
        while (end < rows.Length && !rows[end].HasGroupLabel &&
            (!Model.InBin || rows[end].Deleted?.Date == first.Deleted?.Date)) end++;
        var range = new Microsoft.UI.Xaml.Data.ItemIndexRange(start, (uint)(end - start));
        bool extend = Down(VirtualKey.Control);
        if (!extend) ClearSelection();
        if (extend && Files.SelectedRanges.Any(r => r.FirstIndex <= start && r.LastIndex >= end - 1))
            Files.DeselectRange(range);
        else Files.SelectRange(range);
        FocusList();
    }

    ToggleMenuFlyoutItem HiddenChoice()
    {
        var hidden = new ToggleMenuFlyoutItem { Text = T("显示隐藏项目"), IsChecked = Model.ShowHidden };
        hidden.Click += async (_, _) =>
        {
            if (InUse || Model.InBin || Model.Searching) return;
            if (await Model.SetHiddenAsync(hidden.IsChecked) && TreeToggle.IsChecked == true) PopulateTree();
        };
        return hidden;
    }

    void ZoomFiles(object sender, PointerRoutedEventArgs e)
    {
        if (!Down(VirtualKey.Control) || InUse) return;
        var pointer = e.GetCurrentPoint(ListSurface).Properties;
        if (pointer.IsHorizontalMouseWheel) return;
        e.Handled = true;
        SetView(Math.Clamp(viewMode + Math.Sign(pointer.MouseWheelDelta), 0, 2));
    }

    internal NavigationState PaneState() => Model.Snapshot() with { ViewMode = viewMode, ShowExtensions = showExtensions };

    void UpdateVisibleNames()
    {
        if (Files.ItemsPanelRoot == null) return;
        foreach (var item in Files.ItemsPanelRoot.Children)
            if (item is ListViewItem { ContentTemplateRoot: Grid row }) UpdateDisplayName(row);
    }

    internal async Task<bool> RestorePane(NavigationState state)
    {
        if (!await Model.Restore(state)) return false;
        if (showExtensions != state.ShowExtensions)
        {
            showExtensions = state.ShowExtensions;
            UpdateVisibleNames();
        }
        SetView(Math.Clamp(state.ViewMode, 0, 2), false);
        return true;
    }

    void SetView(int mode, bool focusList = true)
    {
        if (mode == viewMode || InUse || dragRows != null) return;
        StopBox();
        bool regroup = Model.GroupColumn != null && !Model.Searching && !Model.InBin && !Model.InComputer;
        var position = regroup ? CaptureListing(false) : null;
        var selected = listingRows.GetSelectedRanges();
        var focus = Files.SelectedItem;
        viewMode = mode;
        Header.Visibility = Show(mode == 0);
        Files.ItemTemplate = mode == 0 ? detailTemplate : (DataTemplate)Root.Resources["IconTile"];
        Files.ItemsPanel = mode == 0 ? detailPanel :
            (ItemsPanelTemplate)Root.Resources[mode == 1 ? "MediumIcons" : "LargeIcons"];
        Model.SetDetailsView(mode == 0);
        if (regroup)
        {
            if (position != null) RestoreListing(position);
        }
        else
        {
            if (listingRows.SelectionCount == 0) ApplyRanges(selected);
            if (focus != null) Files.ScrollIntoView(focus);
        }
        if (focusList) FocusList();
    }

    void TileLoaded(object sender, RoutedEventArgs e) => RenderTile((Grid)sender);
    void TileChanged(FrameworkElement sender, DataContextChangedEventArgs e)
    {
        if (sender.IsLoaded) RenderTile((Grid)sender);
    }

    void TileUnloaded(object sender, RoutedEventArgs e)
    {
        var row = (Grid)sender;
        row.Tag = null;
        ((Image)row.Children[3]).Source = null;
    }

    async void RenderTile(Grid row)
    {
        PaintSelection(row);
        UpdateDisplayName(row);
        PaintCutIcon(row);
        var fallback = row.Children[2];
        var image = (Image)row.Children[3];
        image.Source = null;
        fallback.Visibility = Visibility.Visible;
        var request = row.Tag = new object();
        if (row.DataContext is not Entry { Folder: false, OriginalPath: null } entry ||
            (!entry.Photo && entry.Kind != "视频")) return;
        await Task.Delay(90);
        if (row.Tag != request) return;
        await thumbnailSlots.WaitAsync();
        try
        {
            if (row.Tag != request) return;
            await Task.Run(() => PreviewReader.Validate(entry.Path));
            if (row.Tag != request) return;
            var file = await StorageFile.GetFileFromPathAsync(entry.Path);
            var mode = entry.Kind == "视频" ? ThumbnailMode.VideosView : ThumbnailMode.PicturesView;
            using var thumbnail = await file.GetThumbnailAsync(mode, 256);
            if (row.Tag != request || thumbnail == null || thumbnail.Type != ThumbnailType.Image) return;
            var bitmap = new BitmapImage { DecodePixelWidth = 256 };
            await bitmap.SetSourceAsync(thumbnail);
            if (row.Tag != request) return;
            image.Source = bitmap;
            fallback.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            // Unsupported codecs and files moved during scrolling retain the type icon.
            System.Diagnostics.Trace.TraceInformation("缩略图不可用：{0}", ex.Message);
        }
        finally { thumbnailSlots.Release(); }
    }
}
