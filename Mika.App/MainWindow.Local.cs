using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class MainWindow
{
    readonly Workspace workspace = new();
    bool showingTool;

    void SearchHere(object sender, RoutedEventArgs args) => ShowSearch(false);

    void ShowSearch(bool natural)
    {
        if (showingTool || CurrentSession is not { Busy: false } session) return;
        var pane = session.Active;
        var search = new LocalSearch(pane.Model.Current, pane.Model.Filter, natural, settings.Engine, ReadKey);
        search.Finished += async file =>
        {
            SearchHost.Content = null;
            SearchLayer.Visibility = Visibility.Collapsed;
            Gear.IsEnabled = Tabs.IsEnabled = true;
            showingTool = false;
            pane.FocusList();
            if (file != null) await pane.Locate(file);
        };
        showingTool = true;
        Gear.IsEnabled = Tabs.IsEnabled = false;
        SearchLayer.Visibility = Visibility.Visible;
        SearchHost.Content = search;
    }

    void DismissSearch(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        => (SearchHost.Content as LocalSearch)?.Dismiss();

    async void OpenWorkspace(object sender, RoutedEventArgs args)
    {
        if (showingTool || CurrentSession is not { Busy: false } session) return;
        var pane = session.Active;
        var entries = pane.References();
        var pin = new Button { Content = $"加入工作区（{entries.Length} 项）", IsEnabled = entries.Length > 0 };
        var remove = new Button { Content = "移除引用", IsEnabled = false };
        var items = new ListView { ItemsSource = workspace.Items, DisplayMemberPath = "Path", MaxHeight = 260 };
        var layout = new StackPanel { Spacing = 12 };
        layout.Children.Add(new TextBlock { Text = "跨标签共享，仅在本次会话保留。移除引用不会删除原件。",
            TextWrapping = TextWrapping.Wrap });
        layout.Children.Add(new TextBlock { Text = entries.Length > 1 ? $"当前选中 {entries.Length} 项" :
            entries.FirstOrDefault()?.Path ?? "", TextWrapping = TextWrapping.Wrap });
        layout.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { pin, remove } });
        layout.Children.Add(items);
        var dialog = new ContentDialog { RequestedTheme = Root.ActualTheme, XamlRoot = Root.XamlRoot, Title = "工作区", Content = layout,
            IsPrimaryButtonEnabled = false, PrimaryButtonText = "定位", CloseButtonText = "关闭" };
        pin.Click += (_, _) => workspace.Pin(entries);
        remove.Click += (_, _) => { if (items.SelectedItem is Entry item) workspace.Unpin(item); };
        items.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = remove.IsEnabled = items.SelectedItem != null;
        showingTool = true;
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && items.SelectedItem is Entry selected)
                await pane.Locate(selected);
        }
        finally { showingTool = false; }
    }
}
