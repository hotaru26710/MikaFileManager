using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mika;

public sealed partial class BrowserPane
{
    sealed record NextPage(DirectoryInfo[] Paths, int Start);
    readonly Dictionary<TreeViewNode, CancellationTokenSource> loadingNodes = [];

    void ToggleTree(object sender, RoutedEventArgs e)
    {
        bool tree = TreeToggle.IsChecked == true;
        FolderTree.Visibility = Show(tree);
        Drives.Visibility = Show(!tree);
        PopulateTree();
    }

    void PopulateTree()
    {
        foreach (var request in loadingNodes.Values) request.Cancel();
        FolderTree.RootNodes.Clear();
        if (TreeToggle.IsChecked != true) return;
        foreach (var button in Drives.Children.OfType<Button>())
            FolderTree.RootNodes.Add(DirectoryNode((string)button.Tag));
    }

    TreeViewNode DirectoryNode(string path, bool hidden = false)
    {
        var name = Path.GetFileName(path);
        var label = new TextBlock
        {
            Tag = path, Text = name.Length == 0 ? path : name,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            AllowDrop = true, Opacity = hidden ? .62 : 1
        };
        label.DragOver += Over;
        label.DragLeave += LeaveList;
        label.Drop += Receive;
        PlaceMenu(label, path);
        return new TreeViewNode { Content = label, HasUnrealizedChildren = true };
    }

    void AddPage(TreeViewNode node, DirectoryInfo[] paths, int start)
    {
        int end = Math.Min(paths.Length, start + 100);
        for (int i = start; i < end; i++)
            node.Children.Add(DirectoryNode(paths[i].FullName, (paths[i].Attributes & FileAttributes.Hidden) != 0));
        if (end < paths.Length)
            node.Children.Add(new TreeViewNode { Content = new TextBlock
            {
                Text = F("加载更多 · 还剩 {0} 项", paths.Length - end), Tag = new NextPage(paths, end)
            }});
    }

    async void ExpandDirectory(TreeView sender, TreeViewExpandingEventArgs args)
    {
        var node = args.Node;
        if (node.Content is not TextBlock { Tag: string path } || !node.HasUnrealizedChildren) return;
        if (loadingNodes.Remove(node, out var old)) old.Cancel();
        using var request = loadingNodes[node] = new();
        var token = request.Token;
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false, AttributesToSkip = Model.ShowHidden ? 0 : FileAttributes.Hidden
        };
        try
        {
            var paths = await Task.Run(() =>
            {
                var folders = new List<DirectoryInfo>();
                foreach (var child in new DirectoryInfo(path).EnumerateDirectories("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    folders.Add(child);
                }
                folders.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
                return folders.ToArray();
            }, token);
            token.ThrowIfCancellationRequested();
            AddPage(node, paths, 0);
            node.HasUnrealizedChildren = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            node.IsExpanded = false;
            Model.Error = ex.Message;
        }
        finally
        {
            if (loadingNodes.GetValueOrDefault(node) == request) loadingNodes.Remove(node);
        }
    }

    void CollapseDirectory(TreeView sender, TreeViewCollapsedEventArgs args)
    {
        var node = args.Node;
        if (loadingNodes.TryGetValue(node, out var request)) request.Cancel();
        node.HasUnrealizedChildren = true;
        node.Children.Clear();
    }

    async void VisitDirectory(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is not TreeViewNode { Content: TextBlock label } node) return;
        if (label.Tag is NextPage page && node.Parent is { } parent)
        {
            parent.Children.Remove(node);
            AddPage(parent, page.Paths, page.Start);
        }
        else if (label.Tag is string path && CanNavigate)
        {
            if (Layout.DisplayMode == SplitViewDisplayMode.Overlay) Layout.IsPaneOpen = false;
            await Model.Navigate(path);
        }
    }
}
