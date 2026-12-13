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

    void UpdatePath()
    {
        segments.Clear();
        for (var part = new DirectoryInfo(Model.Current); part != null; part = part.Parent)
            segments.Add(part.FullName);
        segments.Reverse();
        Crumbs.ItemsSource = segments.Select((path, i) => i == 0 ? path : Path.GetFileName(path)).ToArray();
        foreach (var button in Drives.Children.Concat(Places.Children).OfType<Button>())
        {
            var target = (string)button.Tag;
            bool active = string.Equals(target, Drives.Children.Contains(button) ? segments[0] : Model.Current,
                StringComparison.OrdinalIgnoreCase);
            button.Style = active ? (Style)Root.Resources["ActivePlace"] :
                (Style)Application.Current.Resources["SubtleButtonStyle"];
        }
    }

    async void CrumbClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index >= 0 && args.Index < segments.Count) await Model.Navigate(segments[args.Index]);
    }

    void EditPath(object sender, TappedRoutedEventArgs args)
    {
        for (var el = args.OriginalSource as DependencyObject; el != null; el = VisualTreeHelper.GetParent(el))
            if (el is BreadcrumbBarItem) return;
        BeginEdit();
    }

    void BeginEdit()
    {
        if (Model.Busy) return;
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
    void ClearFilter(object sender, RoutedEventArgs args) => Model.Filter = "";

    void Adapt(double? previousWidth = null)
    {
        double width = Root.ActualWidth;
        static (bool narrow, bool overlay, bool navigation, bool labels) LayoutAt(double w) =>
            (w < 800, w < 1040, w >= 520, w >= 480);

        var (narrow, overlay, navigation, labels) = LayoutAt(width);
        SearchArea.Width = narrow ? double.NaN : Math.Min(402, width * .37);
        StatusLabel.MaxWidth = Math.Max(100, Math.Min(280, width * .38));
        if (previousWidth is double old && LayoutAt(old) == LayoutAt(width)) return;

        Layout.DisplayMode = overlay ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        Layout.IsPaneOpen = !overlay;
        TogglePane.Visibility = Show(overlay);
        Sheet.Margin = new Thickness(overlay ? 8 : 0, 10, 10, 10);
        Grid.SetRow(SearchArea, narrow ? 1 : 0);
        Grid.SetColumn(SearchArea, narrow ? 0 : 2);
        Grid.SetColumnSpan(SearchArea, narrow ? 3 : 1);
        SearchArea.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
        More.Visibility = Show(overlay);
        Forward.Visibility = Refresh.Visibility = Show(navigation);
        foreach (var button in Actions.Children.OfType<Button>())
        {
            button.Visibility = Show(!overlay || (ActionId)button.Tag <= ActionId.Paste);
            ((StackPanel)button.Content).Children[1].Visibility = Show(labels);
        }
    }

    void UpdateState()
    {
        var disk = Path.GetPathRoot(Model.Current)?.TrimEnd('\\') ?? "";
        DiskSearch.Content = "索引搜索";
        DiskSearch.IsEnabled = Model.Idle && disk.Length > 0;
        Back.IsEnabled = Model.Idle && Model.CanBack;
        Forward.IsEnabled = Model.Idle && Model.CanForward;
        Up.IsEnabled = Model.Idle && segments.Count > 1;
        Refresh.IsEnabled = Model.Idle && disk.Length > 0;
        foreach (var button in Actions.Children.OfType<Button>())
            button.IsEnabled = Model.Idle && Available((ActionId)button.Tag);
        Files.IsEnabled = More.IsEnabled = Model.Idle;
        Notice.IsOpen = Model.Error.Length > 0;
        ErrorDetail.Text = Model.Error;
        Empty.Visibility = Show(Model.Idle && Model.Entries.Length == 0 && !Notice.IsOpen);
        EmptyLabel.Text = Model.Filter.Length == 0 ? "此文件夹为空" : "没有匹配项";
        Clear.Visibility = Show(Model.Filter.Length > 0);
        Scope.Text = Model.Searching ? "索引结果" : $"当前目录 · {Model.Heading}";
        Results.Visibility = Show(Model.Searching);
        ResultsTitle.Text =  $"搜索「{Model.Filter}」 · 操作将作用于原文件";
        NameTitle.Text = Model.Searching || Model.TemporaryOrder || Model.LargestFirst.HasValue ? "名称" : "名称  ↑";
        DateTitle.Text = Model.Searching ? "所在路径" : "修改日期";
        SetColumns(Header);
    }

    void FitColumns(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width != args.PreviousSize.Width) SetColumns((Grid)sender);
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
        var bar = (Border)row.FindName("SizeBar");
        double share = showSizeBars && row.DataContext is Entry entry ? Model.SizeShare(entry) : 0;
        double width = share > 0 ? Math.Max(2, share * bar.ActualWidth) : 0;
        bar.Clip.Rect = new Windows.Foundation.Rect(0, 0, width, bar.ActualHeight);
    }

    void PaintSelection(Grid grid)
    {
        bool selected = grid.DataContext is Entry entry && Files.SelectedItems.Contains(entry);
        grid.Children[0].Visibility = Show(selected);
    }

    void SetColumns(Grid grid)
    {
        bool results = Model.Searching;
        if (grid == Header)
        {
            LayoutColumns();
            return;
        }
        ApplyWidths(grid);
        UpdateSizeBar(grid);
        grid.Children[2].Visibility = Show(!results);
        grid.Children[5].Visibility = Show(results);
    }
}
