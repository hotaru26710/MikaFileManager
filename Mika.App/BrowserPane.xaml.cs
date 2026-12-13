using Mika.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Mika;

public sealed partial class BrowserPane : UserControl
{
    public Browser Model { get; } = new(new VolumeIndex());

    readonly nint ownerHandle;
    internal bool InUse => interacting || Model.Busy;
    internal void FocusList() => (CenterOpen ? (Control)ReturnToFiles : Files).Focus(FocusState.Keyboard);

    public BrowserPane(nint handle)
    {
        ownerHandle = handle;
        InitializeComponent();
        CreateActions();
        Root.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width) Adapt(e.PreviousSize.Width);
        };
        Root.Loaded += (_, _) => Adapt();
        Root.ActualThemeChanged += (_, _) => { if (Model.Current.Length > 0) UpdatePath(); };
        Root.DataContext = Model;
        Add(Places, "个人文件夹", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add(Places, "桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Places, "文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        foreach (var drive in DriveInfo.GetDrives())
            Add(Drives, drive.DriveType == DriveType.Fixed ? $"本地磁盘 ({drive.Name[..2]})" : drive.Name, drive.Name);
        Model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(Model.Busy) or nameof(Model.Filter) or nameof(Model.Status))
                UpdateState();
            if (args.PropertyName == nameof(Model.Heading)) UpdatePath();
            if (args.PropertyName != nameof(Model.Heading) || !new UISettings().AnimationsEnabled) return;
            var visual = ElementCompositionPreview.GetElementVisual(Files);
            var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, 0.35f);
            fade.InsertKeyFrame(1, 1);
            fade.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation("Opacity", fade);
        };
    }

    internal Entry[] References()
    {
        if (Files.SelectedItems.Count > 0) return Files.SelectedItems.Cast<Entry>().ToArray();
        return Model.Current.Length > 0 ? [new Entry(Model.Current, true, "")] : [];
    }

    internal async Task Locate(Entry item)
    {
        if (!await LeaveCenter()) return;
        var parent = item.Folder ? item.Path : item.Location;
        await Model.Navigate(parent);
        if (item.Folder || Model.Current != parent || Model.Error.Length > 0) return;
        var row = Model.Entries.FirstOrDefault(e => e.Path == item.Path);
        if (row == null) { Model.Status = "文件已移动或不存在。"; return; }
        Files.SelectedItem = row;
        Files.ScrollIntoView(row);
        FocusList();
    }

    internal async void NewFolder(object sender, RoutedEventArgs args)
    {
        if (InUse || Model.Current.Length == 0) return;
        interacting = true;
        try
        {
            var input = new TextBox { PlaceholderText = "文件夹名称", Header = Model.Current };
            input.Loaded += (_, _) => input.Focus(FocusState.Keyboard);
            if (!await Confirm("新建文件夹", input, "创建")) return;
            var directory = Model.Current;
            var name = input.Text;
            await Model.ModifyAsync(() => Task.Run(() => LocalFiles.CreateFolder(directory, name)));
        }
        finally { interacting = false; }
    }

    void Add(Panel parent, string label, string path)
    {
        if (path.Length == 0) return;
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 13 };
        var icon = label switch { "桌面" => "\uE7F4", "文档" => "\uE8A5", "个人文件夹" => "\uE77B", _ => "\uEDA2" };
        panel.Children.Add(new FontIcon { Glyph = icon, FontSize = 17 });
        panel.Children.Add(new TextBlock { Text = label });
        var button = new Button { Content = panel, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 7, 8, 7),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        button.Click += async (_, _) =>
        {
            if (!await LeaveCenter()) return;
            if (Layout.DisplayMode == SplitViewDisplayMode.Overlay) Layout.IsPaneOpen = false;
            await Model.Navigate(path);
        };
        button.Tag = path;
        button.AllowDrop = true;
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
        Files.Focus(FocusState.Programmatic);
    }

    async void OpenItem(object sender, DoubleTappedRoutedEventArgs e)
    {
        for (var el = e.OriginalSource as DependencyObject; el != null; el = VisualTreeHelper.GetParent(el))
            if (el is ListViewItem { Content: Entry item })
            {
                await Model.Open(item);
                return;
            }
    }

    async void ListKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || interacting || Model.Busy || Files.SelectedItems.Count != 1 ||
            Files.SelectedItem is not Entry item) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) await Model.Open(item);
    }

    async void Search(object sender, RoutedEventArgs args)
    {
        if (Model.Busy || string.IsNullOrWhiteSpace(Model.Filter)) return;
        var dialog = new ContentDialog
        {
            RequestedTheme = Root.ActualTheme, XamlRoot = Content.XamlRoot, Title = $"搜索 {Path.GetPathRoot(Model.Current)} 整个磁盘？",
            Content = "仅支持本地固定 NTFS 磁盘。将读取当前卷的文件名和目录关系，明文保存到 %LOCALAPPDATA%\\Mika。首次索引可能耗时较长，需要卷读取权限。",
            PrimaryButtonText = "索引并搜索", CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await Model.SearchCommand.ExecuteAsync(null);
    }
}
