using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class MainWindow
{
    readonly Workspace workspace = new();
    bool showingTool;
    LocalSearch? activeSearch;
    BrowserPane? activeSearchPane;
    TabViewItem? activeSearchTab;
    bool searchOpen;

    void SearchHere(object sender, RoutedEventArgs args) => ShowSearch(false);

    void ShowSearch(bool natural, BrowserPane? source = null)
    {
        if (showingTool || CurrentSession is not { Busy: false } session) return;
        var pane = source ?? session.Active;
        if (pane.Model.InBin) { pane.FocusSearchBox(); return; }
        string? scope = pane.Model.InComputer ? null : pane.Model.Current;
        var initial = pane.SearchText;
        if (activeSearch != null)
        {
            if (ReferenceEquals(activeSearchPane, pane) && activeSearch.MatchesRequest(scope, initial, natural) &&
                activeSearchTab is { } existing && Tabs.TabItems.Contains(existing))
            {
                if (!ReferenceEquals(Tabs.SelectedItem, existing)) Tabs.SelectedItem = existing;
                OpenSearchLayer();
                return;
            }
            activeSearch.Stop();
        }
        var tab = Tabs.SelectedItem as TabViewItem;
        var search = new LocalSearch(scope, initial, natural, settings.Engine, ReadKey);
        activeSearch = search;
        activeSearchPane = pane;
        activeSearchTab = tab;
        search.Finished += async file => await FinishSearch(search, pane, tab, file);
        search.BackgroundRequested += MinimizeSearch;
        search.StateChanged += UpdateSearchOrb;
        OpenSearchLayer();
    }

    async Task FinishSearch(LocalSearch search, BrowserPane pane, TabViewItem? tab, Entry? file)
    {
        if (!ReferenceEquals(activeSearch, search)) return;
        bool wasOpen = searchOpen;
        activeSearch = null;
        activeSearchPane = null;
        activeSearchTab = null;
        searchOpen = false;
        SearchHost.Content = null;
        SearchLayer.Visibility = Visibility.Collapsed;
        showingTool = false;
        Gear.Visibility = BrowserHost.Visibility = Visibility.Visible;
        UpdateSearchOrb();
        if ((file != null || wasOpen) && tab != null && Tabs.TabItems.Contains(tab))
        {
            Tabs.SelectedItem = tab;
            if (tab.Tag is Session session && session.Panes.Contains(pane)) session.Active = pane;
        }
        if (file != null)
        {
            if (file.Folder) { await pane.Model.Navigate(file.Path); pane.FocusList(); }
            else await pane.Locate(file);
        }
        else if (CurrentSession is { } current) current.Active.FocusList();
    }

    void OpenSearchLayer()
    {
        if (activeSearch == null) return;
        showingTool = true;
        searchOpen = true;
        Gear.Visibility = BrowserHost.Visibility = Visibility.Collapsed;
        SearchLayer.Visibility = Visibility.Visible;
        if (!ReferenceEquals(SearchHost.Content, activeSearch)) SearchHost.Content = activeSearch;
        UpdateSearchOrb();
        activeSearch.Resume();
    }

    void MinimizeSearch()
    {
        if (activeSearch == null || !searchOpen) return;
        searchOpen = false;
        showingTool = false;
        SearchLayer.Visibility = Visibility.Collapsed;
        Gear.Visibility = BrowserHost.Visibility = Visibility.Visible;
        UpdateSearchOrb();
        CurrentSession?.Active.FocusList();
    }

    void ResumeSearch(object sender, RoutedEventArgs args)
    {
        if (activeSearch == null || showingTool) return;
        if (activeSearchTab is { } tab && Tabs.TabItems.Contains(tab) && !ReferenceEquals(Tabs.SelectedItem, tab))
            Tabs.SelectedItem = tab;
        if (activeSearchTab?.Tag is Session session && activeSearchPane != null && session.Panes.Contains(activeSearchPane))
            session.Active = activeSearchPane;
        OpenSearchLayer();
    }

    void EndBackgroundSearch(object sender, RoutedEventArgs args) => activeSearch?.Stop();

    void UpdateSearchOrb()
    {
        if (SearchOrb == null) return;
        bool visible = activeSearch != null && !searchOpen && !showingTool && !expanded;
        SearchOrb.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (activeSearch == null) return;
        int count = activeSearch.Found;
        SearchOrbCount.Text = count > 99 ? "99+" : count.ToString();
        SearchOrbBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchOrbRing.Opacity = activeSearch.IsWorking ? 0.85 : 0;
        var tip = activeSearch.IsWorking ? F("正在搜索 · {0} 项 · 点击返回", count) :
            count > 0 ? F("搜索 · {0} 项 · 点击返回", count) : T("返回搜索");
        ToolTipService.SetToolTip(SearchOrb, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SearchOrb, tip);
        double bottom = !expanded && Bubble.Visibility == Visibility.Visible ? 78 : 16;
        SearchOrb.Margin = new Thickness(0, 0, 16, bottom);
    }

    async void OpenWorkspace(object sender, RoutedEventArgs args)
    {
        if (showingTool || CurrentSession is not { Busy: false } session) return;
        var pane = session.Active;
        var entries = pane.References();
        var pin = new Button { Content = F("加入（{0} 项）", entries.Length), IsEnabled = entries.Length > 0 };
        var remove = new Button { Content = T("移除"), IsEnabled = false };
        var items = new ListView { ItemsSource = workspace.Items, DisplayMemberPath = "Path", MaxHeight = 260 };
        var layout = new StackPanel { Spacing = 12 };
        layout.Children.Add(new TextBlock { Text = entries.Length > 1 ? F("已选 {0} 项", entries.Length) :
            entries.FirstOrDefault()?.Path ?? "", TextWrapping = TextWrapping.Wrap, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["MikaMuted"] });
        layout.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { pin, remove } });
        layout.Children.Add(items);
        var dialog = new ContentDialog { RequestedTheme = Root.ActualTheme, XamlRoot = Root.XamlRoot, Title = T("工作区"), Content = layout,
            IsPrimaryButtonEnabled = false, PrimaryButtonText = T("定位"), CloseButtonText = T("关闭") };
        pin.Click += (_, _) => workspace.Pin(entries);
        remove.Click += (_, _) => { if (items.SelectedItem is Entry item) workspace.Unpin(item); };
        items.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = remove.IsEnabled = items.SelectedItem != null;
        showingTool = true;
        UpdateSearchOrb();
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && items.SelectedItem is Entry selected)
                await pane.Locate(selected);
        }
        finally { showingTool = false; UpdateSearchOrb(); }
    }
}
