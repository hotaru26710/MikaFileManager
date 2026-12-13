using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Microsoft.UI.Input;
using Windows.UI.Core;

namespace Mika;

public sealed partial class MainWindow : Window
{
    sealed class Session(Grid grid, BrowserPane left)
    {
        public Grid Grid { get; } = grid;
        public BrowserPane Left { get; } = left;
        public BrowserPane? Right { get; set; }
        public BrowserPane Active { get; set; } = left;
        public BrowserPane[] Panes => Grid.Children.OfType<BrowserPane>().ToArray();
        public bool Busy => Panes.Any(p => p.InUse);
        public string Layout = "自动";
        public string Group = "";
        public bool Pinned, Linked;
        public double Width = .5, Height = .5;
    }

    Session? CurrentSession => (Tabs.SelectedItem as TabViewItem)?.Tag as Session;
    nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Mika.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowHeader);
        LoadSettings();
        InitializeQueue();
        UpdateCaptionColors();
        Root.SizeChanged += (_, e) =>
        {
            if ((e.PreviousSize.Width < SplitBreakpoint) != (e.NewSize.Width < SplitBreakpoint))
                ArrangeSession();
        };
        Root.Loaded += (_, _) =>
        {
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id,
                Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
            var scale = Root.XamlRoot.RasterizationScale;
            int width = Math.Min((int)(1240 * scale), area.Width);
            int height = Math.Min((int)(750 * scale), area.Height);
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2,
                area.Y + (area.Height - height) / 2, width, height));
        };
        Root.ActualThemeChanged += (_, _) => UpdateCaptionColors();
        var start = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(arg => arg != "--dark");
        if (start != null || !RestoreWorkspace()) AddTab(start ?? settings.StartPath());
        CurrentSession?.Active.RestoreJobs();
        Closed += (_, _) => SaveWorkspace();
    }

    void UpdateCaptionColors()
    {
        var bar = AppWindow.TitleBar;
        if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported()) return;

        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var ink = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = ink;
        bar.ButtonInactiveForegroundColor = dark ? Microsoft.UI.Colors.LightGray : Microsoft.UI.Colors.DimGray;
        bar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(24, ink.R, ink.G, ink.B);
        bar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(40, ink.R, ink.G, ink.B);
    }

    void AddTab(string path, Mika.Core.LayoutState? state = null)
    {
        var grid = new Grid { ColumnSpacing = 2, RowSpacing = 2 };
        var left = new BrowserPane(Handle);
        var session = new Session(grid, left);
        var tab = new TabViewItem { Content = grid, Tag = session, Header = "新标签",
            IconSource = new FontIconSource { Glyph = "\uE8B7" } };
        tab.AllowDrop = true;
        tab.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            e.Handled = true;
        };
        tab.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            e.Handled = true;
            var deferral = e.GetDeferral();
            try
            {
                Tabs.SelectedItem = tab;
                e.AcceptedOperation = await session.Active.CopyFromTab(e.DataView)
                    ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
                    : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            }
            catch (Exception ex) { session.Active.Model.Status = ex.Message; }
            finally { deferral.Complete(); }
        };
        grid.Children.Add(left);
        Tabs.TabItems.Add(tab);
        Tabs.SelectedItem = tab;
        Watch(tab, session, left);
        if (state == null) _ = left.Model.Navigate(path);
        else RestoreLayout(tab, session, state);
        ArrangeSession();
    }

    void Watch(TabViewItem tab, Session session, BrowserPane pane)
    {
        pane.Configure(settings);
        pane.ShareRequested += folder => OpenConnection(pane, folder);
        void Update()
        {
            tab.Header = (session.Pinned ? "📌 " : "") + (session.Group.Length == 0 ? "" : session.Group + " · ") + session.Active.Model.Heading;
            Highlight(session);
            ToolTipService.SetToolTip(tab, session.Active.Model.Current);
            if (ReferenceEquals(Tabs.SelectedItem, tab)) Title = $"{tab.Header} — Mika 文件管理器";
        }
        pane.GotFocus += (_, _) =>
        {
            if (session.Active == pane) return;
            session.Active = pane;
            Update();
        };
        pane.Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(pane.Model.Heading)) return;
            Update();
            if (session.Linked && session.Active == pane)
                foreach (var other in session.Panes.Where(p => p != pane && p.Model.Current != pane.Model.Current))
                    _ = other.Model.Navigate(pane.Model.Current);
        };
    }

    void NewTab(TabView sender, object args)
    {
        if (CurrentSession?.Active.Model.Current is { Length: > 0 } path) AddTab(settings.TabPath(path));
    }

    void CloseTab(TabView sender, TabViewTabCloseRequestedEventArgs args) => RemoveTab(args.Tab);

    void RemoveTab(TabViewItem tab)
    {
        if (tab.Tag is not Session s || s.Busy || s.Pinned) return;
        if (Tabs.TabItems.Count == 1) { Close(); return; }
        recentlyClosed.Push(Snapshot(s));
        Tabs.TabItems.Remove(tab);
    }

    void TabChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CurrentSession is not { } s) return;
        Title = $"{s.Active.Model.Heading} — Mika 文件管理器";
        ArrangeSession();
    }

    void ToggleSplit(object sender, RoutedEventArgs args)
    {
        if (CurrentSession is not { } s) return;
        if (s.Layout != "自动") { SetLayout("单栏"); return; }
        if (!s.Busy && s.Left.Model.Current.Length > 0)
        {
            if (s.Right == null)
            {
                s.Right = new BrowserPane(Handle);
                Watch((TabViewItem)Tabs.SelectedItem, s, s.Right);
                s.Grid.Children.Add(s.Right);
                _ = s.Right.Model.Navigate(s.Left.Model.Current);
            }
            else
            {
                s.Grid.Children.Remove(s.Right);
                s.Right = null;
                s.Active = s.Left;
                ((TabViewItem)Tabs.SelectedItem).Header = s.Left.Model.Heading;
                Title = $"{s.Left.Model.Heading} — Mika 文件管理器";
            }
        }
        ArrangeSession();
    }

    const double SplitBreakpoint = 940;

    void ArrangeSession()
    {
        if (CurrentSession is not { } s || Split == null) return;
        Split.IsChecked = s.Right != null;
        Highlight(s);
        if (s.Layout != "自动") { ArrangeCustom(s); return; }
        s.Grid.ColumnDefinitions.Clear();
        s.Grid.RowDefinitions.Clear();
        if (s.Right == null) return;
        bool vertical = Root.ActualWidth < SplitBreakpoint;
        for (int i = 0; i < 2; i++)
        {
            if (vertical) s.Grid.RowDefinitions.Add(new RowDefinition());
            else s.Grid.ColumnDefinitions.Add(new ColumnDefinition());
        }
        Grid.SetColumn(s.Right, vertical ? 0 : 1);
        Grid.SetRow(s.Right, vertical ? 1 : 0);
    }

    void WindowKeys(object sender, KeyRoutedEventArgs e)
    {
        if (connection != null && e.Key == VirtualKey.Escape) { CloseConnection(); e.Handled = true; return; }
        if (showingTool || CurrentSession is not { } s) return;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrl && e.Key == VirtualKey.J) ExpandQueue();
        else if (s.Active.CenterOpen && ctrl && (e.Key is VirtualKey.F or VirtualKey.Q ||
            shift && e.Key is VirtualKey.P or VirtualKey.N)) return;
        else if (s.Busy) return;
        else if (ctrl && e.Key == VirtualKey.F) SearchHere(sender, e);
        else if (ctrl && e.Key == VirtualKey.Q) ShowSearch(true);
        else if (ctrl && shift && e.Key == VirtualKey.P) OpenWorkspace(sender, e);
        else if (ctrl && shift && e.Key == VirtualKey.N) s.Active.NewFolder(sender, e);
        else if (ctrl && shift && e.Key == VirtualKey.T) Reopen();
        else if (ctrl && e.Key == VirtualKey.T) NewTab(Tabs, e);
        else if (ctrl && e.Key == VirtualKey.W) RemoveTab((TabViewItem)Tabs.SelectedItem);
        else if (ctrl && e.Key == VirtualKey.Tab) Tabs.SelectedIndex = (Tabs.SelectedIndex + 1) % Tabs.TabItems.Count;
        else if (e.Key == VirtualKey.F6 && s.Right != null)
            s.Panes[(Array.IndexOf(s.Panes, s.Active) + 1) % s.Panes.Length].FocusList();
        else return;
        e.Handled = true;
    }
}
