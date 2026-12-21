using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mika;

public sealed partial class MainWindow
{
    async Task ProbeSearch(BrowserPane pane, string root, Action<string> log)
    {
        var first = Directory.CreateDirectory(Path.Combine(root, "find-first")).FullName;
        var next = Directory.CreateDirectory(Path.Combine(root, "find-next")).FullName;
        File.WriteAllText(Path.Combine(first, "blue.txt"), "one");
        File.WriteAllText(Path.Combine(next, "blue.txt"), "two");
        File.WriteAllText(Path.Combine(next, "green.txt"), "three");
        await pane.Model.Navigate(first);
        pane.Model.Filter = "blue";
        await Task.Delay(50);
        pane.ProbeSearchBox();
        ShowSearch(false, pane);
        await Task.Delay(250);
        var original = activeSearch ?? throw new Exception("search did not open");
        await original.CheckResult(first, "blue.txt");
        original.Minimize();
        if (searchOpen || activeSearch != original) throw new Exception("search not minimized");
        ShowSearch(false, pane);
        if (activeSearch != original || !searchOpen) throw new Exception("same scope did not resume");
        original.Minimize();
        await pane.Model.Navigate(next);
        pane.Model.Filter = "blue";
        ShowSearch(false, pane);
        await Task.Delay(250);
        if (activeSearch == original || activeSearch == null) throw new Exception("search resumed previous directory");
        await activeSearch.CheckResult(next, "blue.txt");
        var newer = activeSearch;
        newer.Minimize();
        pane.Model.Filter = "green";
        ShowSearch(false, pane);
        await Task.Delay(250);
        if (activeSearch == newer || activeSearch == null) throw new Exception("search ignored new query");
        await activeSearch.CheckResult(next, "green.txt");
        var current = activeSearch;
        await current.ChangeQueryDuringScan(next);
        current.Minimize();
        pane.Model.Filter = "";
        ShowSearch(false, pane);
        await Task.Delay(100);
        if (activeSearch == null || activeSearch.HasSession) throw new Exception("cleared filter restored previous search");
        activeSearch.Minimize();
        pane.Model.Filter = "green";
        ShowSearch(true, pane);
        await Task.Delay(120);
        if (activeSearch == null || !activeSearch.IsNaturalAndIdle())
            throw new Exception("natural search did not wait for explicit submission");
        activeSearch.Stop();
        pane.Model.Filter = "";
        ShowSearch(false, pane);
        await Task.Delay(100);
        activeSearch!.Minimize();
        if (searchOpen || activeSearch != null || SearchOrb.Visibility != Visibility.Collapsed)
            throw new Exception("empty search left a background task");
        log("search scope, resume, changed query, cancellation and natural mode OK");
    }
}

public sealed partial class BrowserPane
{
    internal void ProbeSearchBox()
    {
        FocusSearchBox();
        if (FilterBox.SelectionStart != 0 || FilterBox.SelectedText != "blue")
            throw new Exception("inline search did not select its contents");
    }
}

public sealed partial class LocalSearch
{
    internal bool IsNaturalAndIdle() => ReadOnlyQuery && !IsWorking && plan == null && Found == 0;

    internal async Task CheckResult(string root, string file)
    {
        for (int i = 0; i < 200 && IsWorking; i++) await Task.Delay(20);
        if (IsWorking || directory != root || results.Length != 1 || results[0].Path != Path.Combine(root, file))
            throw new Exception($"unexpected search result {directory} / {Query.Text} / {Summary.Text}");
    }

    internal async Task ChangeQueryDuringScan(string root)
    {
        Query.Text = "blue";
        RunSearch(this, new RoutedEventArgs());
        if (!Query.IsEnabled || !QueryClear.IsEnabled) throw new Exception("scan locked query editing");
        Query.Text = "green";
        RunSearch(this, new RoutedEventArgs());
        await CheckResult(root, "green.txt");
        await Task.Delay(120);
        await CheckResult(root, "green.txt");
        Query.Text = "blue";
        RunSearch(this, new RoutedEventArgs());
        ClearQuery(this, new RoutedEventArgs());
        await Task.Delay(150);
        if (Query.Text.Length != 0 || Found != 0 || HasSession || Matches.Visibility != Visibility.Collapsed)
            throw new Exception("clear allowed stale search results");
        Query.Text = "green";
        RunSearch(this, new RoutedEventArgs());
        await CheckResult(root, "green.txt");
    }
}
