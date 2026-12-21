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
        public (string Layout, bool Split, bool Vertical)? Arranged;
        public string Group = "";
        public bool Pinned, Linked;
        public double Width = .5, Height = .5;
    }

    Session? CurrentSession => (Tabs.SelectedItem as TabViewItem)?.Tag as Session;
    nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public MainWindow(string? initialPath = null)
    {
        InitializeComponent();
        Title = T("Mika 文件管理器");
        Motion.Fades(FeedbackToast, SettingsPage, SearchLayer, ConnectionLayer);
        feedbackTimer.Tick += (_, _) => HideFeedback();
        FeedbackToast.PointerEntered += (_, _) => feedbackTimer.Stop();
        FeedbackToast.PointerExited += (_, _) => { if (FeedbackToast.Visibility == Visibility.Visible) feedbackTimer.Start(); };
        Closed += (_, _) => feedbackTimer.Stop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Mika.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowHeader);
        if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
            Caption.SizeChanged += (_, _) => UpdateCaptionInsets();
            Root.Loaded += (_, _) => UpdateCaptionInsets();
        }
        LoadSettings();
        AppWindow.Closing += (_, e) => { if (DeferClose()) e.Cancel = true; };
        BrowserHost.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => CancelDeferredClose()), true);
        Closed += (_, _) =>
        {
            Root.ActualThemeChanged -= ThemeChanged;
            if (MikaApplication.WindowsOpen.Count == 1) BrowserPane.ReleaseClipboard();
            closeRequest++;
            var closingSearch = activeSearch;
            activeSearch = null;
            closingSearch?.Stop();
        };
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
        Root.ActualThemeChanged += ThemeChanged;
        var args = Environment.GetCommandLineArgs().Skip(1).Where(arg => arg != "--dark").ToArray();
        if (initialPath != null) AddTab(initialPath);
        else if (args.Length == 2 && args[0] == "--open-folder" && Path.IsPathFullyQualified(args[1]))
            AddTab(args[1]);
        else if (args.Length > 0)
        {
            var select = args[0].StartsWith("/select,", StringComparison.OrdinalIgnoreCase);
            var start = select ? args[0][8..] : args[0];
            if (start.Length == 0 && args.Length > 1) start = args[1];
            if (start == "--select" && args.Length > 1) { select = true; start = args[1]; }
            try
            {
                start = Path.GetFullPath(Environment.ExpandEnvironmentVariables(start.Trim('"')));
                AddTab(start, external: true, select: select);
            }
            catch (Exception ex) { AddTab(settings.StartPath()); Warn(ex.Message); }
        }
        else if (!RestoreWorkspace()) AddTab(settings.StartPath());
        CurrentSession?.Active.SetConcurrency(settings.TransferConcurrency);
        CurrentSession?.Active.RestoreJobs();
        if (BrowserPane.Jobs.Count > 0 && !sample.IsEnabled)
        {
            QueueChanged(null, new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
            RefreshPendingCount();
        }
        if (initialPath == null && args.Length == 0) Closed += (_, _) => SaveWorkspace();
    }

    void UpdateCaptionInsets()
    {
        // Keep the settings button outside both the drag region and system buttons.
        if (Root.XamlRoot == null || AppWindow?.TitleBar is not { } bar) return;
        double scale = Root.XamlRoot.RasterizationScale;
        var padding = new Thickness(bar.LeftInset / scale, 0, bar.RightInset / scale, 0);
        if (!Caption.Padding.Equals(padding)) Caption.Padding = padding;
    }

    void ThemeChanged(FrameworkElement sender, object args) => UpdateCaptionColors();

    void UpdateCaptionColors()
    {
        // XAML can deliver a final theme change after the native window has gone away.
        if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported() ||
            AppWindow?.TitleBar is not { } bar) return;

        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var ink = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = ink;
        bar.ButtonInactiveForegroundColor = dark ? Microsoft.UI.Colors.LightGray : Microsoft.UI.Colors.DimGray;
        bar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(24, ink.R, ink.G, ink.B);
        bar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(40, ink.R, ink.G, ink.B);
    }

    // Each open tab owns its visual tree. Collapsing keeps realized rows and scroll
    // state intact, while excluding inactive pages from layout during a resize.
    Session? visiblePage;

    void ShowPage(Session next)
    {
        if (visiblePage == next) return;
        if (visiblePage != null)
        {
            foreach (var pane in visiblePage.Panes) pane.SetTabActive(false);
            visiblePage.Grid.Visibility = Visibility.Collapsed;
        }
        visiblePage = next;
        next.Grid.Visibility = Visibility.Visible;
        foreach (var pane in next.Panes) pane.SetTabActive(true);
    }

    internal void OpenExternalFolder(string path)
    {
        if (showingTool || CurrentSession?.Busy == true)
        {
            MikaApplication.OpenWindow(path);
            return;
        }
        AddTab(path);
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter &&
            presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) presenter.Restore();
        Activate();
    }

    void AddTab(string path, Mika.Core.LayoutState? state = null, bool external = false, bool select = false)
    {
        var grid = new Grid { ColumnSpacing = 2, RowSpacing = 2 };
        var left = new BrowserPane(Handle);
        var session = new Session(grid, left);
        var tab = new TabViewItem { Tag = session, Header = T("新标签"),
            IconSource = new FontIconSource { Glyph = "\uE8B7" } };
        tab.AllowDrop = true;
        tab.DragOver += (_, e) =>
        {
            if (session.Active.Model.InBin || session.Active.Model.InComputer || !e.DataView.Contains(BrowserPane.RestoreFormat) &&
                !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = BrowserPane.TransferOperation(e.AllowedOperations, session.Active.Model.Current);
            e.Handled = true;
        };
        tab.Drop += async (_, e) =>
        {
            if (session.Active.Model.InBin || session.Active.Model.InComputer || !e.DataView.Contains(BrowserPane.RestoreFormat) &&
                !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            e.Handled = true;
            var deferral = e.GetDeferral();
            try
            {
                var pane = session.Active;
                string target = pane.Model.Current;
                var operation = BrowserPane.TransferOperation(e.AllowedOperations, target);
                Tabs.SelectedItem = tab;
                e.AcceptedOperation = await pane.DropFiles(e.DataView, target, operation)
                    ? operation : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            }
            catch (Exception ex) { session.Active.Model.Error = ex.Message; }
            finally { deferral.Complete(); }
        };
        grid.Children.Add(left);
        grid.Visibility = Visibility.Collapsed;
        tabPages.Children.Add(grid);
        Tabs.TabItems.Add(tab);
        Tabs.SelectedItem = tab;
        ShowPage(session);
        Watch(tab, session, left);
        if (state != null) RestoreLayout(tab, session, state);
        else if (external && select && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) != null)
            _ = left.Locate(new Mika.Core.Entry(Path.TrimEndingDirectorySeparator(path), false, ""));
        else if (external)
        {
            left.Model.Address = path;
            left.Model.GoCommand.Execute(null);
        }
        else _ = left.Model.Navigate(path);
        ArrangeSession();
    }

    readonly DispatcherTimer feedbackTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    Func<Task>? feedbackUndo;

    void Warn(string message)
    {
        CancelDeferredClose();
        Feedback(message, null);
    }

    void Feedback(string message, Func<Task>? undo)
    {
        feedbackTimer.Stop();
        feedbackUndo = undo;
        FeedbackText.Text = message.Trim();
        ToolTipService.SetToolTip(FeedbackText, message);
        UndoButton.Visibility = undo == null ? Visibility.Collapsed : Visibility.Visible;
        WarningIcon.Visibility = undo == null ? Visibility.Visible : Visibility.Collapsed;
        TransferNotice.Visibility = Visibility.Collapsed;
        FeedbackToast.Visibility = Visibility.Visible;
        Motion.Reflow(FeedbackToast, -12, 0);
        feedbackTimer.Start();
    }

    void HideFeedback()
    {
        feedbackTimer.Stop();
        feedbackUndo = null;
        FeedbackToast.Visibility = Visibility.Collapsed;
        if (noticeJob != null) TransferNotice.Visibility = Visibility.Visible;
    }

    void DismissFeedback(object sender, RoutedEventArgs args) => HideFeedback();

    async void UndoFeedback(object sender, RoutedEventArgs args)
    {
        var undo = feedbackUndo;
        HideFeedback();
        if (undo != null) await undo();
    }

    void Watch(TabViewItem tab, Session session, BrowserPane pane)
    {
        pane.Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(pane.Model.Error) && pane.Model.Error.Length > 0) Warn(pane.Model.Error);
        };
        pane.UndoOffered += (message, undo) =>
        {
            if (CurrentSession?.Active == pane) Feedback(message, undo);
        };
        pane.Configure(settings);
        pane.LocalRequested += natural => ShowSearch(natural, pane);
        pane.OtherPane = () => session.Panes.Length == 2 ? session.Panes.FirstOrDefault(p => p != pane) : null;
        pane.PinRequested += entries =>
        {
            workspace.Pin(entries);
            pane.Model.Status = F("工作区共 {0} 项 · Ctrl+Shift+P 查看", workspace.Items.Count);
        };
        pane.LoadPins(settings.PinnedFolders);
        pane.TogglePinRequested += TogglePinnedFolder;
        pane.FolderTabRequested += path => AddTab(path);
        pane.ShareRequested += folder => OpenConnection(pane, folder);
        void Update()
        {
            UpdateTabHeader(tab, session);
            Highlight(session);
            ToolTipService.SetToolTip(tab, session.Active.Model.Current);
            if (ReferenceEquals(Tabs.SelectedItem, tab) && tab.Header is string header)
                Title = $"{header} — {T("Mika 文件管理器")}";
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
        if (ReferenceEquals(tab, activeSearchTab)) activeSearch?.Stop();
        if (Tabs.TabItems.Count == 1) { if (!DeferClose()) Close(); return; }
        recentlyClosed.Push(Snapshot(s));
        Tabs.TabItems.Remove(tab);
        tabPages.Children.Remove(s.Grid);
    }

    void TabChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CurrentSession is not { } s) return;
        ShowPage(s);
        Title = $"{s.Active.Model.Heading} — {T("Mika 文件管理器")}";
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
                Title = $"{s.Left.Model.Heading} — {T("Mika 文件管理器")}";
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
        bool vertical = s.Layout == "自动" && s.Right != null && Root.ActualWidth < SplitBreakpoint;
        var layout = (s.Layout, s.Right != null, vertical);
        if (s.Arranged == layout) return;
        if (s.Arranged is { Layout: "自动", Split: true } prior && s.Layout == "自动" &&
            s.Right is { IsLoaded: true } right && prior.Vertical != vertical)
            Motion.Reflow(right, vertical ? 18 : -18, vertical ? -18 : 18);
        s.Arranged = layout;
        if (s.Layout != "自动") { ArrangeCustom(s); return; }
        s.Grid.ColumnDefinitions.Clear();
        s.Grid.RowDefinitions.Clear();
        if (s.Right == null) return;
        for (int i = 0; i < 2; i++)
        {
            if (vertical) s.Grid.RowDefinitions.Add(new RowDefinition());
            else s.Grid.ColumnDefinitions.Add(new ColumnDefinition());
        }
        Grid.SetColumn(s.Right, vertical ? 0 : 1);
        Grid.SetRow(s.Right, vertical ? 1 : 0);
    }

    void ShowQueue(object sender, RoutedEventArgs args) => ExpandQueue();

    bool updatingCount;

    void RefreshPendingCount()
    {
        if (updatingCount) return;
        updatingCount = DispatcherQueue.TryEnqueue(() =>
        {
            updatingCount = false;
            int count = BrowserPane.Jobs.Count;
            int pending = BrowserPane.PendingJobCount;
            TransferStrip.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            PendingCount.Text = pending > 0 ? F("待处理 · {0} 项", pending) : F("传输队列 · {0} 项", count);
        });
    }

    void WindowKeys(object sender, KeyRoutedEventArgs e)
    {
        if (CloseStrip.Visibility == Visibility.Visible)
        {
            CancelDeferredClose();
            if (e.Key == VirtualKey.Escape) { e.Handled = true; return; }
        }
        if (expanded && e.Key == VirtualKey.Escape) { CollapseQueue(); e.Handled = true; return; }
        if (connection != null && e.Key == VirtualKey.Escape) { CloseConnection(); e.Handled = true; return; }
        if (searchOpen && activeSearch != null)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown) activeSearch.Minimize();
            }
            else if (e.Key is VirtualKey.E or VirtualKey.F &&
                InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
            {
                e.Handled = true;
                activeSearch.Resume();
            }
            return;
        }
        if (showingTool || CurrentSession is not { } s) return;
        s.Active.NavigationShortcut(e);
        if (e.Handled) return;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrl && e.Key == VirtualKey.J) ShowQueue(sender, e);
        else if (s.Busy) return;
        else if (ctrl && !shift && e.Key is >= VirtualKey.Number1 and <= VirtualKey.Number9)
        {
            int index = e.Key == VirtualKey.Number9 ? Tabs.TabItems.Count - 1 : (int)e.Key - (int)VirtualKey.Number1;
            if (index >= 0 && index < Tabs.TabItems.Count) Tabs.SelectedIndex = index;
        }
        else if (ctrl && e.Key == VirtualKey.F) SearchHere(sender, e);
        else if (ctrl && e.Key == VirtualKey.Q) ShowSearch(true);
        else if (ctrl && shift && e.Key == VirtualKey.P) OpenWorkspace(sender, e);
        else if (ctrl && shift && e.Key == VirtualKey.N) s.Active.NewFolder(sender, e);
        else if (ctrl && e.Key == VirtualKey.N)
        {
            if (!e.KeyStatus.WasKeyDown) MikaApplication.OpenWindow(s.Active.Model.Current);
        }
        else if (ctrl && shift && e.Key == VirtualKey.T) Reopen();
        else if (ctrl && e.Key == VirtualKey.T) NewTab(Tabs, e);
        else if (ctrl && e.Key == VirtualKey.W) RemoveTab((TabViewItem)Tabs.SelectedItem);
        else if (ctrl && e.Key == VirtualKey.Tab) Tabs.SelectedIndex = (Tabs.SelectedIndex + (shift ? -1 : 1) + Tabs.TabItems.Count) % Tabs.TabItems.Count;
        else if (e.Key == VirtualKey.F6 && s.Right != null)
            s.Panes[(Array.IndexOf(s.Panes, s.Active) + 1) % s.Panes.Length].FocusList();
        else return;
        e.Handled = true;
    }
}
