using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class VersionPanel : UserControl
{
    readonly PlatformStore store;
    readonly Entry entry;
    readonly Stack<long> previous = [];
    long cursor = long.MaxValue;
    VersionHistory? scope;
    VersionPage? page;
    CancellationTokenSource? pending;
    bool closed;
    static int writes;

    internal static bool HasPendingWrites => Volatile.Read(ref writes) > 0;
    internal event Action? Dismissed;
    internal event Action<string>? Restored;

    internal VersionPanel(PlatformStore store, Entry entry)
    {
        this.store = store;
        this.entry = entry;
        InitializeComponent();
        Target.Text = entry.Name.Length == 0 ? entry.Path : entry.Name;
        ToolTipService.SetToolTip(Target, entry.Path);
        Unloaded += (_, _) => Stop();
    }

    internal void Stop()
    {
        closed = true;
        pending?.Cancel();
    }

    void Close(object sender, RoutedEventArgs args) => Dismissed?.Invoke();

    void CancelOperation(object sender, RoutedEventArgs args)
    {
        Cancel.IsEnabled = false;
        pending?.Cancel();
    }

    void SetStatus(string text)
    {
        Feedback.Text = text;
        Message.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateControls()
    {
        bool ready = pending == null;
        Reload.IsEnabled = ready;
        Save.IsEnabled = Protect.IsEnabled = VersionsList.IsEnabled = ready && scope != null;
        Previous.IsEnabled = ready && previous.Count > 0;
        Next.IsEnabled = ready && page?.Next != null;
        Restore.IsEnabled = ready && VersionsList.SelectedItem is SavedVersion { Bytes: not null };
        Cancel.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        Cancel.IsEnabled = !ready;
    }

    void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        Legacy.Visibility = VersionsList.SelectedItem is SavedVersion { Record.Snapshot: null } ?
            Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
    }

    void DisplayPage(VersionPage result)
    {
        page = result;
        Save.Visibility = entry.Folder ? Visibility.Collapsed : Visibility.Visible;
        Protect.Visibility = page.Protection is FolderProtection.Off or FolderProtection.On ? Visibility.Visible : Visibility.Collapsed;
        Protect.IsChecked = page.Protection == FolderProtection.On;
        Policy.Text = page.Protection switch
        {
            FolderProtection.Inherited => T("上级文件夹已开启保护。"),
            FolderProtection.On => T("受保护的文件夹不能整体删除。"),
            _ => ""
        };
        Policy.Visibility = Policy.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        VersionsList.ItemsSource = page.Items;
        VersionsList.Visibility = page.Items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = page.Items.Length > 0 || previous.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Previous.Visibility = Next.Visibility = previous.Count > 0 || page.Next != null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async Task LoadAsync(long before = long.MaxValue, bool back = false,
        Func<VersionHistory, CancellationToken, string?>? write = null, string? status = null)
    {
        if (closed || pending != null) return;
        using var request = new CancellationTokenSource();
        pending = request;
        UpdateControls();
        SetStatus(status ?? T("正在加载…"));
        bool applied = false;
        if (write != null) Interlocked.Increment(ref writes);
        try
        {
            var token = request.Token;
            var history = scope ?? await Task.Run(() => new VersionHistory(store, entry), token);
            if (write != null)
            {
                string? path = await Task.Run(() => write(history, token), token);
                applied = true;
                if (path != null)
                {
                    if (!closed) Restored?.Invoke(path);
                    return;
                }
            }
            var result = await Task.Run(() => history.Read(before, token), token);
            if (closed) return;
            scope = history;
            if (back) previous.Pop();
            else if (before == long.MaxValue) previous.Clear();
            else previous.Push(cursor);
            cursor = before;
            DisplayPage(result);
            SetStatus(applied ? T("已保存") : result.Items.Length == 0 ? T("暂无版本") : "");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!closed) SetStatus(applied ? T("已保存") : T("已取消"));
        }
        catch (Exception error)
        {
            if (!closed) SetStatus(error.Message);
            else System.Diagnostics.Trace.TraceWarning(error.Message);
        }
        finally
        {
            if (write != null) Interlocked.Decrement(ref writes);
            pending = null;
            if (!closed)
            {
                if (!applied) Protect.IsChecked = page?.Protection == FolderProtection.On;
                UpdateControls();
            }
        }
    }

    async void RefreshPage(object sender, RoutedEventArgs args) => await LoadAsync();
    async void NextPage(object sender, RoutedEventArgs args)
    {
        if (page?.Next is long next) await LoadAsync(next);
    }
    async void PreviousPage(object sender, RoutedEventArgs args)
    {
        if (previous.TryPeek(out var before)) await LoadAsync(before, back: true);
    }

    async void ChangeProtection(object sender, RoutedEventArgs args)
    {
        bool enabled = Protect.IsChecked == true;
        await LoadAsync(write: (history, token) => { history.SetProtection(enabled, token); return null; });
    }

    async void SaveCurrent(object sender, RoutedEventArgs args) =>
        await LoadAsync(write: (history, token) => { history.Save(token); return null; }, status: T("正在保存版本…"));

    async void RestoreVersion(object sender, RoutedEventArgs args)
    {
        if (VersionsList.SelectedItem is SavedVersion { Bytes: not null } version)
            await LoadAsync(write: (history, token) => history.Restore(version.Record, token), status: T("正在恢复版本…"));
    }
}
