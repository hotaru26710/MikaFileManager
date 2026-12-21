using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Mika.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    readonly List<string> segments = [];
    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void HighlightPane(bool active) => ActiveEdge.Visibility = Show(active);

    void UpdatePath()
    {
        // Returning to an ancestor should reveal the child we came from.
        int parent = segments.FindIndex(path => path.Equals(Model.Current, StringComparison.OrdinalIgnoreCase));
        if (parent >= 0 && parent + 1 < segments.Count)
        {
            var child = segments[parent + 1];
            var row = Model.Entries.FirstOrDefault(e => e.Folder && e.Path.Equals(child, StringComparison.OrdinalIgnoreCase));
            if (row != null)
            {
                Files.SelectedItem = row;
                Files.ScrollIntoView(row);
            }
        }
        segments.Clear();
        if (Model.InComputer || Model.InBin) segments.Add(Model.Current);
        else for (var part = new DirectoryInfo(Model.Current); part != null; part = part.Parent)
            segments.Add(part.FullName);
        segments.Reverse();
        Crumbs.ItemsSource = segments.Select((path, i) => i == 0 ? T(path) : Path.GetFileName(path)).ToArray();
        var selected = CurrentPlaceButton();
        foreach (var button in Drives.Children.Concat(Places.Children).Concat(PinnedPlaces.Children).OfType<Button>())
            UpdatePlace(button, selected);
    }

    Button? CurrentPlaceButton()
    {
        if (segments.Count == 0) return null;
        bool Matches(Button candidate) => string.Equals((string)candidate.Tag, Model.Current, StringComparison.OrdinalIgnoreCase);
        return PinnedPlaces.Children.Concat(Places.Children).OfType<Button>().FirstOrDefault(Matches)
            ?? Drives.Children.OfType<Button>().FirstOrDefault(drive =>
                string.Equals((string)drive.Tag, segments[0], StringComparison.OrdinalIgnoreCase));
    }

    static void UpdatePlace(Button button, Button? selected)
    {
        if (button.IsLoaded) VisualStateManager.GoToState(button, button == selected ? "Active" : "Inactive", true);
    }

    void NavigationHistory(object sender, RightTappedRoutedEventArgs args)
    {
        args.Handled = true;
        if (!CanNavigate) return;
        var state = Model.Snapshot();
        bool previous = ReferenceEquals(sender, Back);
        var paths = previous ? state.Back : state.Forward;
        var menu = Motion.Menu();
        for (int i = 0; i < Math.Min(25, paths.Length); i++)
        {
            int index = i;
            var item = new MenuFlyoutItem { Text = T(paths[i]) };
            ToolTipService.SetToolTip(item, paths[i]);
            item.Click += async (_, _) => await Model.JumpHistory(previous, index, paths[index]);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.ShowAt((FrameworkElement)sender);
    }

    async void CrumbClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (CanNavigate && args.Index >= 0 && args.Index < segments.Count) await Model.Navigate(segments[args.Index]);
    }

    void EditPath(object sender, TappedRoutedEventArgs args)
    {
        for (var el = args.OriginalSource as DependencyObject; el != null; el = VisualTreeHelper.GetParent(el))
            if (el is BreadcrumbBarItem) return;
        BeginEdit();
    }

    void BeginEdit()
    {
        if (!CanNavigate) return;
        Model.CancelNavigation();
        Model.Address = Model.Current;
        PathBox.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Editor.Focus(FocusState.Keyboard);
        Editor.SelectAll();
    }

    void AddressBlur(object sender, RoutedEventArgs args) => EndEdit();

    void EndEdit()
    {
        PathBox.Visibility = Visibility.Visible;
        Editor.Visibility = Visibility.Collapsed;
        Model.Address = Model.Current;
    }

    void ToggleSidebar(object sender, RoutedEventArgs args) => Layout.IsPaneOpen = !Layout.IsPaneOpen;
    void ClearFilter(object sender, RoutedEventArgs args)
    {
        Model.Filter = "";
        Model.SetConditions(null, null, null);
    }

    void ResizeSidebar(object sender, Microsoft.UI.Xaml.Controls.Primitives.DragDeltaEventArgs args) =>
        SetSidebarWidth(Layout.OpenPaneLength + args.HorizontalChange);

    void SetSidebarWidth(double width)
    {
        double next = Math.Clamp(width, 208, Math.Max(208, (Root.XamlRoot?.Size.Width ?? Root.ActualWidth) / 2));
        if (Layout.OpenPaneLength != next) Layout.OpenPaneLength = next;
    }

    async void SortHeader(object sender, TappedRoutedEventArgs args)
    {
        await Model.SortAsync(Grid.GetColumn((TextBlock)sender) switch
        {
            1 => Model.Searching ? "Location" : "Date",
            2 => "Kind",
            3 => "Size",
            _ => "Name"
        });
    }

    void Recalculate(object sender, RightTappedRoutedEventArgs args) => ResetUsage(true);

    void Adapt(double? previousWidth = null)
    {
        SetSidebarWidth(Layout.OpenPaneLength);
        double width = Root.ActualWidth;
        static (bool narrow, bool overlay, bool navigation) LayoutAt(double w) =>
            (w < 800, w < 1040, w >= 520);

        var (narrow, overlay, navigation) = LayoutAt(width);
        double searchWidth = narrow ? double.NaN : Math.Min(402, Math.Round(width * .37));
        if (!SearchArea.Width.Equals(searchWidth)) SearchArea.Width = searchWidth;
        if (previousWidth is double old && LayoutAt(old) == LayoutAt(width)) return;

        if (previousWidth is > 0 && width > 0 && Root.IsLoaded)
        {
            var previous = LayoutAt(previousWidth.Value);
            if (previous.narrow != narrow) Motion.Reflow(SearchArea, 0, narrow ? -16 : 16);
            if (previous.overlay != overlay) Motion.Reflow(Model.InComputer ? ComputerView : Sheet, overlay ? 24 : -24, 0);
        }
        if (previousWidth == null || LayoutAt(previousWidth.Value).overlay != overlay)
        {
            Layout.DisplayMode = overlay ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
            Layout.IsPaneOpen = !overlay;
        }
        TogglePane.Visibility = Show(overlay);
        Sheet.CornerRadius = new CornerRadius(overlay ? 0 : 8, 0, 0, 0);
        Grid.SetRow(SearchArea, narrow ? 1 : 0);
        Grid.SetColumn(SearchArea, narrow ? 0 : 2);
        Grid.SetColumnSpan(SearchArea, narrow ? 3 : 1);
        SearchArea.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
        Forward.Visibility = Refresh.Visibility = Show(navigation);
    }

    void ViewOptions(object sender, RoutedEventArgs args)
    {
        if (InUse) return;
        var menu = Motion.Menu();
        AddViewChoices(menu);
        var sort = new MenuFlyoutItem { Text = T("按大小排序") };
        sort.Click += async (_, _) => await Model.SortAsync("Size");
        var refresh = new MenuFlyoutItem { Text = T("重新统计文件夹大小"), IsEnabled = Model.Idle && !Model.Searching };
        refresh.Click += (_, _) => ResetUsage(true);
        menu.Items.Add(sort);
        if (Model.InBin)
        {
            var deleted = new MenuFlyoutItem { Text = T("按删除时间排序") };
            deleted.Click += async (_, _) => await Model.SortAsync("Deleted");
            menu.Items.Add(deleted);
        }
        else menu.Items.Add(refresh);
        menu.ShowAt((FrameworkElement)sender);
    }

    void UpdateStatus() =>
        StatusLabel.Text = Model.Status == Model.Error ? F("{0:N0} 个项目", Model.Entries.Length) : Model.Status;

    async void RefreshOrCancel(object sender, RoutedEventArgs args)
    {
        if (StopEdit() || Model.CancelNavigation()) return;
        if (!InUse) await RefreshListing();
    }

    string? refreshLabel;

    void UpdateNavigation()
    {
        bool available = Model.Idle || Model.Reading;
        Back.IsEnabled = available && Model.CanBack;
        Forward.IsEnabled = available && Model.CanForward;
        Up.IsEnabled = available && Path.IsPathFullyQualified(Model.Current);
        bool checking = (copyCheck ?? preparingDeletion) is { IsCancellationRequested: false };
        bool changingNames = renaming is { IsCancellationRequested: false };
        bool canStop = checking || changingNames || Model.Reading;
        Refresh.IsEnabled = canStop || Model.Idle && Model.Current.Length > 0;
        string label = changingNames ? T("停止重命名") : checking ? T("停止核对") : Model.Reading ? T("停止读取") : T("刷新");
        if (refreshLabel == label) return;
        refreshLabel = label;
        RefreshSymbol.Glyph = canStop ? "\uE711" : "\uE72C";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Refresh, label);
        ToolTipService.SetToolTip(Refresh, changingNames ? T("停止重命名 (Esc)") :
            checking ? T("停止核对 (Esc)") : Model.Reading ? T("停止读取 (Esc)") : T("刷新 (F5)"));
    }

    void UpdateState()
    {
        UpdateStatus();
        UpdateDestination();
        var disk = Path.GetPathRoot(Model.Current)?.TrimEnd('\\') ?? "";
        DiskSearch.Content = (Model.Searching ? Model.ResultScope : T("当前目录")) + " ▾";
        ToolTipService.SetToolTip(DiskSearch, Model.Searching ? Model.ResultLocations : T("搜索范围与筛选条件"));
        ShowConditions();
        DiskSearch.IsEnabled = Model.Idle && disk.Length > 0;
        UpdateNavigation();
        CreateFolder.Visibility = Show(!Model.InBin);
        UpdateQuickActions();
        // Disabling the entire ListView propagates state to every row and transfers
        // keyboard focus to another pane. Block input without detaching focus.
        Files.IsHitTestVisible = More.IsEnabled = Model.Idle;
        Empty.Visibility = Show(Model.Idle && Model.Entries.Length == 0 && inlineMode == InlineMode.None);
        EmptyLabel.Text = Model.Filter.Length == 0 && !Model.HasConditions ? (Model.InBin ? T("回收站为空") : T("此文件夹为空")) : T("没有匹配项");
        Clear.Visibility = Show(Model.Filter.Length > 0 || Model.HasConditions);
        Results.Visibility = Show(Model.Searching);
        ResultsTitle.Text = F("搜索结果 · {0}", Model.ResultLocations);
        string Arrow(string column) => Model.SortColumn != column ? "" : Model.Descending ? "  ↓" : "  ↑";
        NameTitle.Text = T("名称") + Arrow("Name");
        DateTitle.Text = Model.Searching ? T("所在路径") + Arrow("Location") : T("修改时间") + Arrow("Date");
        KindTitle.Text = T("文件类型") + Arrow("Kind");
        SizeTitle.Text = T("大小") + Arrow("Size");
        SetColumns(Header);
    }

    void FitColumns(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width != args.PreviousSize.Width) LayoutColumns();
    }

    void RowLoaded(object sender, RoutedEventArgs args)
    {
        var grid = (Grid)sender;
        SetColumns(grid);
        PaintSelection(grid);
    }

    void RowChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Grid grid && grid.IsLoaded)
        {
            SetColumns(grid);
            PaintSelection(grid);
        }
    }

    bool showSizeBars = true;
    internal bool ShowSizeBars
    {
        get => showSizeBars;
        set
        {
            if (showSizeBars == value) return;
            showSizeBars = value;
            if (Files.ItemsPanelRoot == null) return;
            foreach (var item in Files.ItemsPanelRoot.Children)
                if (item is ListViewItem { ContentTemplateRoot: Grid row }) UpdateSizeBar(row);
        }
    }

    void SizeBarChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is Border { Parent: Grid row }) UpdateSizeBar(row);
    }

    void UpdateSizeBar(Grid row)
    {
        if (row.FindName("SizeBar") is not Border bar) return;
        double share = showSizeBars && row.DataContext is Entry entry ? Model.SizeShare(entry) : 0;
        double width = share > 0 ? Math.Max(2, share * bar.ActualWidth) : 0;
        bar.Clip.Rect = new Windows.Foundation.Rect(0, 0, width, bar.ActualHeight);
    }

    void RowPointer(object sender, PointerRoutedEventArgs args)
    {
        var row = (Grid)sender;
        var point = args.GetCurrentPoint(row);
        bool touch = point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch;
        var position = point.Position;
        bool inside = position.X >= 0 && position.X < row.ActualWidth && position.Y >= (viewMode == 0 ? row.RowDefinitions[0].ActualHeight : 0) && position.Y < row.ActualHeight;
        ((Border)row.FindName("RowHover")).Opacity = !inside ? 0 : point.IsInContact ? 1 : touch ? 0 : .62;
    }

    void RowLeave(object sender, PointerRoutedEventArgs args) =>
        ((Border)((Grid)sender).FindName("RowHover")).Opacity = 0;

    void PaintSelection(Grid grid, bool? isSelected = null)
    {
        grid.Opacity = grid.DataContext is Entry { IsHidden: true } ? .62 : 1;
        bool selected = isSelected ?? false;
        if (!isSelected.HasValue && listingRows.SelectionCount > 0)
        {
            for (DependencyObject? node = grid; node != null && node != Files; node = VisualTreeHelper.GetParent(node))
                if (node is ListViewItem item) { selected = listingRows.IsSelected(Files.IndexFromContainer(item)); break; }
        }
        grid.Children[0].Opacity = selected ? 1 : 0;
    }

    const int GroupHeight = 24;

    void SetColumns(Grid grid)
    {
        if (grid == Header)
        {
            LayoutColumns();
            return;
        }
        UpdateDisplayName(grid);
        PaintCutIcon(grid);
        bool header = grid.DataContext is Entry { HasGroupLabel: true };
        grid.RowDefinitions[0].Height = new GridLength(header ? GroupHeight : 0);
        grid.Height = header ? 40 + GroupHeight : 40;
        ApplyWidths(grid);
        UpdateSizeBar(grid);
    }
}
