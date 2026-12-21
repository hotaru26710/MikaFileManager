using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Mika.Core;
using System.Text.Json;

namespace Mika;

public sealed partial class MainWindow
{
    readonly Stack<LayoutState> recentlyClosed = new();
    static string SessionPath => Path.ChangeExtension(SettingsPath, "tabs.json");

    static LayoutState Snapshot(Session s) => new(s.Panes.Select(p => p.PaneState()).ToArray(),
        Array.IndexOf(s.Panes, s.Active), s.Layout, s.Pinned, s.Group, s.Width, s.Height)
        { BackgroundTabs = s.Panes.Select(p => p.BackgroundTabs.ToArray()).ToArray() };

    static void UpdateTabHeader(TabViewItem tab, Session session, bool force = false)
    {
        if (!force && tab.Header is TextBox) return;
        tab.Header = (session.Group.Length == 0 ? "" : session.Group + " · ") + session.Active.Model.Heading;
        tab.IconSource = new FontIconSource { Glyph = session.Pinned ? "\uE718" : "\uE8B7" };
    }

    void BeginTabGroupEdit(TabViewItem tab, Session session)
    {
        if (session.Busy || tab.Header is TextBox) return;
        var input = new TextBox
        {
            Text = session.Group, PlaceholderText = T("组名"), Width = 120, FontSize = 12,
            Padding = new Thickness(6, 2, 6, 2), BorderThickness = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        var finished = false;
        void Finish(bool commit)
        {
            if (finished) return;
            finished = true;
            if (commit) session.Group = input.Text.Trim();
            UpdateTabHeader(tab, session, true);
            if (ReferenceEquals(Tabs.SelectedItem, tab)) Title = $"{tab.Header} — {T("Mika 文件管理器")}";
            CurrentSession?.Active.FocusList();
        }
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Finish(true); }
            else if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; Finish(false); }
        };
        input.LostFocus += (_, _) => Finish(true);
        input.Loaded += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        tab.Header = input;
    }

    void SaveWorkspace()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
            var open = Tabs.TabItems.OfType<TabViewItem>()
                .Select(tab => (Tab: tab, State: Snapshot((Session)tab.Tag)))
                .Where(item => item.State.Panes.All(p => Browser.IsLocation(p.Path))).ToArray();
            if (open.Length == 0) return;
            // The saved index must refer to the filtered list, not the live tab strip.
            int selected = Math.Max(0, Array.FindIndex(open, item => ReferenceEquals(item.Tab, Tabs.SelectedItem)));
            var temp = SessionPath + "." + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, JsonSerializer.Serialize(new SavedWorkspace(selected, open.Select(item => item.State).ToArray())));
            File.Move(temp, SessionPath, true);
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
    }

    record SavedWorkspace(int Index, LayoutState[] Tabs);

    internal LayoutState[] CaptureTabs() => Tabs.TabItems.OfType<TabViewItem>()
        .Select(t => Snapshot((Session)t.Tag)).Where(t => t.Panes.All(p => Browser.IsLocation(p.Path))).ToArray();

    internal void OpenLayouts(LayoutState[] layouts)
    {
        var previous = Tabs.TabItems.OfType<TabViewItem>().ToArray();
        foreach (var layout in layouts)
            if (layout.Panes.Length is 1 or 2 or 4 && layout.Panes.All(p => p.Path == Browser.Computer || Directory.Exists(p.Path)))
                AddTab(layout.Panes[0].Path,layout);
        if (Tabs.TabItems.Count == previous.Length) throw new IOException(T("没有可用的布局路径"));
        foreach (var tab in previous) RemoveTab(tab);
    }

    bool RestoreWorkspace()
    {
        if (!File.Exists(SessionPath)) return false;
        try
        {
            var saved = JsonSerializer.Deserialize<SavedWorkspace>(File.ReadAllText(SessionPath))!;
            foreach (var state in saved.Tabs)
            {
                if (state.Panes.Length is not (1 or 2 or 4) ||
                    state.Panes.Any(p => !Browser.IsLocation(p.Path) || p.Path.StartsWith(@"\\") ||
                        p.Back == null || p.Forward == null)) continue;
                AddTab(state.Panes[0].Path, state);
            }
            if (Tabs.TabItems.Count > 0) Tabs.SelectedIndex = Math.Clamp(saved.Index, 0, Tabs.TabItems.Count - 1);
        }
        catch (Exception ex) { loadWarning = T("恢复布局失败：") + ex.Message; }
        return Tabs.TabItems.Count > 0;
    }

    void Reopen()
    {
        if (recentlyClosed.TryPop(out var state)) AddTab(state.Panes[0].Path, state);
    }

    void RestoreLayout(TabViewItem tab, Session s, LayoutState state)
    {
        s.Pinned = state.Pinned;
        tab.IsClosable = !s.Pinned;
        s.Group = state.Group ?? "";
        s.Width = Math.Clamp(state.Width, .15, .85);
        s.Height = Math.Clamp(state.Height, .15, .85);
        ResizePanes(tab, s, state.Panes.Length);
        s.Layout = state.Layout;
        var panes = s.Panes;
        s.Active = panes[Math.Clamp(state.Active, 0, panes.Length - 1)];
        UpdateTabHeader(tab, s);
        for (int i = 0; i < panes.Length; i++)
        {
            if (state.BackgroundTabs?.ElementAtOrDefault(i) is { } tabs)
                panes[i].BackgroundTabs.AddRange(tabs.Where(t => Browser.IsLocation(t.Path) && t.Back != null && t.Forward != null));
            _ = panes[i].RestorePane(state.Panes[i]);
        }
    }

    void ResizePanes(TabViewItem tab, Session s, int count)
    {
        foreach (var extra in s.Panes.Skip(count)) s.Grid.Children.Remove(extra);
        while (s.Panes.Length < count)
        {
            var pane = new BrowserPane(Handle);
            Watch(tab, s, pane);
            s.Grid.Children.Add(pane);
        }
        s.Right = s.Panes.ElementAtOrDefault(1);
        if (!s.Panes.Contains(s.Active)) s.Active = s.Left;
    }

    void SetLayout(string layout)
    {
        if (CurrentSession is not { } s || s.Busy) return;
        var path = s.Active.Model.Current;
        var old = s.Panes.Length;
        ResizePanes((TabViewItem)Tabs.SelectedItem, s, layout switch { "单栏" => 1, "四栏" => 4, _ => 2 });
        foreach (var pane in s.Panes.Skip(old)) _ = pane.Model.Navigate(path);
        s.Layout = layout == "单栏" ? "自动" : layout;
        s.Arranged = null;
        foreach (var thumb in s.Grid.Children.OfType<Thumb>().ToArray()) s.Grid.Children.Remove(thumb);
        ArrangeSession();
        s.Active.FocusList();
    }

    static void Highlight(Session s)
    {
        foreach (var pane in s.Panes)
            pane.HighlightPane(pane == s.Active && s.Right != null);
    }

    static void ArrangeCustom(Session s)
    {
        var grid = s.Grid;
        foreach (var thumb in grid.Children.OfType<Thumb>().ToArray()) grid.Children.Remove(thumb);
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        int columns = s.Layout == "上下" ? 1 : 2;
        int rows = s.Layout == "左右" ? 1 : 2;
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
        for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new());
        int pos = 0;
        foreach (var pane in s.Panes)
        {
            Grid.SetColumn(pane, pos % columns);
            Grid.SetRow(pane, pos++ / columns);
        }
        void Apply()
        {
            if (columns == 2)
            {
                grid.ColumnDefinitions[0].Width = new(s.Width, GridUnitType.Star);
                grid.ColumnDefinitions[1].Width = new(1 - s.Width, GridUnitType.Star);
            }
            if (rows == 2)
            {
                grid.RowDefinitions[0].Height = new(s.Height, GridUnitType.Star);
                grid.RowDefinitions[1].Height = new(1 - s.Height, GridUnitType.Star);
            }
        }
        Apply();
        if (columns == 2)
        {
            var thumb = new Thumb { Width = 6, HorizontalAlignment = HorizontalAlignment.Right, Opacity = .45 };
            Grid.SetRowSpan(thumb, rows);
            grid.Children.Add(thumb);
            thumb.DragDelta += (_, e) => { s.Width = Math.Clamp(s.Width + e.HorizontalChange / Math.Max(1, grid.ActualWidth), .15, .85); Apply(); };
        }
        if (rows == 2)
        {
            var thumb = new Thumb { Height = 6, VerticalAlignment = VerticalAlignment.Bottom, Opacity = .45 };
            Grid.SetColumnSpan(thumb, columns);
            grid.Children.Add(thumb);
            thumb.DragDelta += (_, e) => { s.Height = Math.Clamp(s.Height + e.VerticalChange / Math.Max(1, grid.ActualHeight), .15, .85); Apply(); };
        }
    }

    void PaneMenu(object sender, RoutedEventArgs args)
    {
        if (CurrentSession is not { } s) return;
        var tab = (TabViewItem)Tabs.SelectedItem;
        var menu = Motion.Menu();
        void Item(string label, Action action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (s.Busy) return;
        foreach (var layout in new[] { "单栏", "左右", "上下", "四栏" }) Item(T(layout), () => SetLayout(layout));
        Item(T("新建栏内标签"), () => s.Active.OpenPaneTab(settings.TabPath(s.Active.Model.Current)));
        foreach (var state in s.Active.BackgroundTabs.ToArray())
            Item(T("切换栏内标签 ·") + " " + state.Path, () => s.Active.SwitchPaneTab(state));
        if (s.Active.BackgroundTabs.Count > 0)
        {
            Item(T("关闭当前栏内标签"), () => s.Active.SwitchPaneTab(s.Active.BackgroundTabs[^1], true));
            if (s.Right != null)
                Item(T("移至下一栏"), () =>
                {
                    var from = s.Active;
                    var to = s.Panes[(Array.IndexOf(s.Panes, from) + 1) % s.Panes.Length];
                    to.BackgroundTabs.Add(from.PaneState());
                    from.SwitchPaneTab(from.BackgroundTabs[^1], true);
                });
        }
        Item(T("工作区") + "  Ctrl+Shift+P", () => OpenWorkspace(sender, args));
        Item(T("远程设备"), () => OpenRemote(sender, args));
        Item(T("复制标签"), () => AddTab(s.Active.Model.Current, Snapshot(s) with { Pinned = false }));
        Item(s.Pinned ? T("取消固定") : T("固定标签"), () => { s.Pinned = !s.Pinned; tab.IsClosable = !s.Pinned; UpdateTabHeader(tab, s); });
        Item(T("标签分组"), () => BeginTabGroupEdit(tab, s));
        if (recentlyClosed.Count > 0) Item(T("恢复关闭的标签  Ctrl+Shift+T"), Reopen);
        if (s.Right != null) Item(T("对比前两栏"), () => Compare(s));
        if (s.Right != null) Item(s.Linked ? T("关闭同步导航") : T("同步到活动目录"), () => s.Linked = !s.Linked);
        Item(T("打开所在位置"), async () =>
        {
            if (s.Active.References().FirstOrDefault() is { } entry)
                await s.Active.Locate(entry with { Folder = false });
        });
        menu.ShowAt((FrameworkElement)sender);
    }
}
