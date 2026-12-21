using Mika.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mika;

public sealed partial class BrowserPane : UserControl
{
    public Browser Model { get; } = new(new VolumeIndex());

    readonly nint ownerHandle;
    readonly VisibleEntries listingRows = new();
    internal bool InUse => interacting || Model.Busy || inlineMode != InlineMode.None;
    bool CanNavigate => !interacting && (Model.Idle || Model.Reading) && inlineMode == InlineMode.None;
    internal void FocusList() => (Model.InComputer ? (Control)ComputerView : Files).Focus(FocusState.Programmatic);

    public BrowserPane(nint handle)
    {
        ownerHandle = handle;
        Model.FileLocated += item => SelectPath(item.Path);
        InitializeComponent();
        Motion.Fades(DestinationBar, PropertyHost);
        Unloaded += (_, _) => { CancelSystemMenu(); CloseProperties(); };
        Root.AddHandler(PointerPressedEvent, new PointerEventHandler(MouseNavigation), true);
        ListSurface.AddHandler(PointerPressedEvent, new PointerEventHandler(BeginBox), true);
        boxScroll.Tick += (_, _) => UpdateBox(scroll: true);
        ListSurface.Loaded += (_, _) => { CutChanged -= RefreshCutIcons; CutChanged += RefreshCutIcons; RefreshCutIcons(); };
        ListSurface.Unloaded += (_, _) => { CutChanged -= RefreshCutIcons; StopBox(); };
        Root.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width) Adapt(e.PreviousSize.Width);
        };
        Root.Loaded += InitializeChrome;
        void InitializeChrome(object sender, RoutedEventArgs args)
        {
            Root.Loaded -= InitializeChrome;
            Adapt();
        }
        Root.ActualThemeChanged += (_, _) => { if (Model.Current.Length > 0) UpdatePath(); };
        detailPanel = Files.ItemsPanel;
        detailTemplate = Files.ItemTemplate;
        ListSurface.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(ZoomFiles), true);
        Files.ItemsSource = listingRows;
        Model.CapturePosition = CaptureListing;
        Model.RestorePosition += RestoreListing;
        Root.DataContext = Model;
        BuildQuickActions();
        Add(Places, Browser.Computer, Browser.Computer);
        Add(Places, "个人文件夹", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add(Places, Browser.Bin, Browser.Bin);
        Add(Places, "桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Places, "文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add(Places, "下载", DownloadsPath());
        Add(Places, "图片", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        Add(Places, "音乐", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        Add(Places, "视频", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        foreach (var drive in DriveInfo.GetDrives())
            Add(Drives, drive.DriveType == DriveType.Fixed ? $"{T("本地磁盘")} ({drive.Name[..2]})" : drive.Name, drive.Name);
        Model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Model.Busy) && Model.Busy) CancelSystemMenu();
            if (args.PropertyName == nameof(Model.Entries))
            {
                StopBox();
                ClearSelection();
                listingRows.Reset(Model.Entries);
                // Type-ahead prefixes belong to the previous folder's entries.
                prefix = "";
                lastCharacter = 0;
            }
            // Navigation publishes several intermediate states. Commit toolbar and column
            // changes together when Busy clears, keeping the status text live meanwhile.
            if (Model.Busy && args.PropertyName == nameof(Model.Status)) UpdateStatus();
            else if (args.PropertyName == nameof(Model.Busy) ||
                !Model.Busy && args.PropertyName is (nameof(Model.Filter) or nameof(Model.Entries) or nameof(Model.Status)))
                UpdateState();
            if (args.PropertyName == nameof(Model.Heading))
            {
                if (propertyLocation != Model.Current) CloseProperties();
                UpdatePath();
                ShowLocation();
            }
        };
    }

    Entry[] SelectedRows()
    {
        var rows = listingRows.SelectedRows();
        return Model.Searching ? rows.DistinctBy(row => row.Path, StringComparer.Ordinal).ToArray() : rows;
    }

    internal Entry[] References()
    {
        if (listingRows.SelectionCount > 0) return SelectedRows();
        return !Model.InComputer && Model.Current.Length > 0 ? [new Entry(Model.Current, true, "")] : [];
    }

    internal async Task Locate(Entry item)
    {
        var parent = item.Folder ? item.Path : item.Location;
        await Model.Navigate(parent);
        if (item.Folder || !Model.Current.Equals(parent, StringComparison.OrdinalIgnoreCase) || Model.Error.Length > 0) return;
        var row = Model.Entries.FirstOrDefault(e => e.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
        if (row == null) { Model.Error = T("文件已移动或不存在。"); return; }
        Files.SelectedItem = row;
        Files.ScrollIntoView(row);
        FocusList();
    }

    internal void NewFolder(object sender, RoutedEventArgs args) => BeginNewFolder();

    void Add(Panel parent, string label, string path)
    {
        if (path.Length == 0) return;
        var panel = new Grid { ColumnSpacing = 11 };
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = label switch { "下载" => "\uE896", "音乐" => "\uE8D6", Browser.Computer => "\uE770", "图片" => "\uEB9F", "视频" => "\uE714", Browser.Bin => "\uE74D", "桌面" => "\uE7F4", "文档" => "\uE8A5", "个人文件夹" => "\uE77B", _ => "\uEDA2" };
        panel.Children.Add(new FontIcon { Glyph = icon, FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
        if (parent != PinnedPlaces) label = T(label);
        var caption = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(caption, 1);
        panel.Children.Add(caption);
        var button = new Button { Content = panel, CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 7, 8, 7),
            Style = (Style)Root.Resources["Place"] };
        if (parent != FolderGrid) button.Loaded += (_, _) => UpdatePlace(button, CurrentPlaceButton());
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        button.Click += async (_, _) =>
        {
            if (!CanNavigate) return;
            if (Layout.DisplayMode == SplitViewDisplayMode.Overlay) Layout.IsPaneOpen = false;
            await Model.Navigate(path);
        };
        button.Tag = path;
        PlaceMenu(button, path);
        button.AllowDrop = path is not (Browser.Bin or Browser.Computer);
        button.DragOver += Over;
        button.DragLeave += LeaveList;
        button.Drop += Receive;
        parent.Children.Add(button);
    }

    void AddressKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        e.Handled = true;
        if (e.Key == VirtualKey.Enter) Model.GoCommand.Execute(null);
        EndEdit();
        FocusList();
    }

    async void OpenItem(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!InUse && Row(e.OriginalSource) is { } item) await Model.Open(item);
    }

    async void ListKey(object sender, KeyRoutedEventArgs e)
    {
        if (Model.Busy)
        {
            if (e.Key is not (VirtualKey.Tab or VirtualKey.Escape)) e.Handled = true;
            return;
        }
        if (inlineMode != InlineMode.None) return;
        if (!interacting && e.Key is VirtualKey.F10 or VirtualKey.Application &&
            !Down(VirtualKey.Control) && !Down(VirtualKey.Menu) && Down(VirtualKey.Shift) == (e.Key == VirtualKey.F10))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown && !fileMenuOpen)
                OpenKeyboardMenu(FocusManager.GetFocusedElement(Files.XamlRoot) as DependencyObject);
            return;
        }
        if (e.Key != VirtualKey.Enter || interacting || listingRows.SelectionCount != 1 ||
            listingRows.FirstSelected is not Entry item) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) await Model.Open(item);
    }

    async void Search(object sender, RoutedEventArgs args)
    {
        if (Model.Busy || string.IsNullOrWhiteSpace(Model.Filter)) return;
        var dialog = new ContentDialog
        {
            RequestedTheme = Root.ActualTheme, XamlRoot = Content.XamlRoot, Title = F("搜索 {0} 整个磁盘？", Path.GetPathRoot(Model.Current)),
            Content = T("仅支持本地固定 NTFS 磁盘。将读取当前卷的文件名和目录关系，明文保存到 %LOCALAPPDATA%\\Mika。首次索引可能耗时较长，需要卷读取权限。"),
            PrimaryButtonText = T("索引并搜索"), CloseButtonText = T("取消")
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await Model.SearchCommand.ExecuteAsync(null);
    }
}
