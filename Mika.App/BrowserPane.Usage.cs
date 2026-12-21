using Microsoft.UI.Xaml.Input;
using Mika.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    internal List<NavigationState> BackgroundTabs { get; } = [];

    internal async void OpenPaneTab(string path)
    {
        if (InUse || Model.Current.Length == 0) return;
        var old = PaneState();
        if (await RestorePane(new(path, [], [], null))) BackgroundTabs.Add(old);
    }

    internal async void SwitchPaneTab(NavigationState state, bool close = false)
    {
        if (InUse) return;
        var old = PaneState();
        if (!await RestorePane(state)) return;
        BackgroundTabs.Remove(state);
        if (!close) BackgroundTabs.Add(old);
    }

    ManagerSettings preferences = new();
    CancellationTokenSource? measuring;
    FileSystemWatcher? changes;
    readonly Dictionary<string, Entry> usage = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim scans = new(2);
    bool subscribed;
    bool tabActive = true;
    bool showingUsage;

    internal void SetTabActive(bool active)
    {
        if (tabActive == active) return;
        tabActive = active;
        if (!active)
        {
            CancelSystemMenu();
            StopUsage();
            ClosePreview();
            CancelInline();
            if (!interacting) ClearCatalogs();
        }
        else if (IsLoaded) ResetUsage();
    }

    internal void Configure(ManagerSettings options)
    {
        ShowSizeBars = options.ShowSizeBars;
        preferences = options;
        if (!subscribed)
        {
            subscribed = true;
            Root.ActualThemeChanged += (_, _) =>
            {
                RenderPreview();
            };
            Model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(Model.Heading))
                {
                    showingUsage = false;
                    ResetUsage();
                }
                if (e.PropertyName == nameof(Model.Searching) && Model.Searching) StopUsage();
            };
            Unloaded += (_, _) => { StopUsage(); ClosePreview(); if (!interacting) ClearCatalogs(); FilesChanged -= OnTransfer; };
            Loaded += (_, _) => { FilesChanged -= OnTransfer; FilesChanged += OnTransfer; ResetUsage(); };
            if (IsLoaded) FilesChanged += OnTransfer;
        }
        ResetUsage();
    }

    string? refreshFolder;
    long refreshAfter;

    async void OnTransfer(TransferSpec job)
    {
        if (!tabActive) return;
        if (!job.Destination.Equals(Model.Current, StringComparison.OrdinalIgnoreCase) &&
            !(job.Move && Path.GetDirectoryName(job.Source)?.Equals(Model.Current, StringComparison.OrdinalIgnoreCase) == true)) return;
        // One trailing refresh per pane. A run of small files should not create and
        // cancel thousands of delays on the dispatcher.
        refreshAfter = Environment.TickCount64 + 300;
        bool waiting = refreshFolder != null;
        refreshFolder = Model.Current;
        if (waiting) return;
        long remaining;
        while ((remaining = refreshAfter - Environment.TickCount64) > 0)
            await Task.Delay((int)remaining);

        var folder = refreshFolder;
        refreshFolder = null;
        if (folder == Model.Current && tabActive && IsLoaded && !Model.Searching && !InUse &&
            !fileMenuOpen && !Model.TemporaryOrder && dragRows == null && boxPointer == null)
            await RefreshListing();
    }

    Task RefreshListing() => Model.RefreshCommand.ExecuteAsync(null);

    ListingPosition? CaptureListing(bool history)
    {
        int first = Files.ItemsPanelRoot switch
        {
            Microsoft.UI.Xaml.Controls.ItemsStackPanel panel => panel.FirstVisibleIndex,
            Microsoft.UI.Xaml.Controls.ItemsWrapGrid tiles => tiles.FirstVisibleIndex,
            _ => -1
        };
        var rows = Model.Entries;
        string? top = first > 0 && first < rows.Length ? rows[first].Path : null;
        int count = listingRows.SelectionCount;
        // Do not retain tens of thousands of paths for each history step or
        // silently turn a large selection into a partial one.
        if (history && count > 4096) count = 0;
        if (count == 0 && top == null) return null;
        HashSet<string> selected = new(count, StringComparer.Ordinal);
        if (count != 0)
            foreach (var range in listingRows.GetSelectedRanges())
            {
                int end = Math.Min(range.LastIndex, rows.Length - 1);
                for (int i = range.FirstIndex; i <= end; i++) selected.Add(rows[i].Path);
            }
        return new(top, selected);
    }

    void RestoreListing(ListingPosition position)
    {
        if (!IsLoaded) return;
        if (position.Selected.Count != 0) SelectMatching(row => position.Selected.Contains(row.Path));
        if (position.Top != null && Model.Entries.FirstOrDefault(row => row.Path == position.Top) is { } top)
            Files.ScrollIntoView(top, Microsoft.UI.Xaml.Controls.ScrollIntoViewAlignment.Leading);
        else if (Files.SelectedItem != null) Files.ScrollIntoView(Files.SelectedItem);
    }

    FileSystemWatcher? listing;

    void WatchListing()
    {
        try
        {
            var watcher = listing = new(Model.Current)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes |
                    NotifyFilters.LastWrite | NotifyFilters.Size
            };
            var queue = DispatcherQueue;
            int pending = 0;
            void Schedule(object sender, EventArgs args)
            {
                if (Interlocked.Exchange(ref pending, 1) != 0) return;
                queue.TryEnqueue(async () =>
                {
                    do
                    {
                        await Task.Delay(650);
                        if (watcher != listing || !tabActive || !IsLoaded) return;
                    }
                    while (fileMenuOpen || InUse || dragRows != null || boxPointer != null ||
                        Editor.FocusState != Microsoft.UI.Xaml.FocusState.Unfocused);
                    Interlocked.Exchange(ref pending, 0);
                    if (Model.Searching || Model.TemporaryOrder) return;
                    await RefreshListing();
                });
            }
            watcher.Created += Schedule;
            watcher.Deleted += Schedule;
            watcher.Renamed += Schedule;
            watcher.Changed += Schedule;
            watcher.Error += Schedule;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            listing?.Dispose();
            listing = null;
            Model.Status = F("自动刷新不可用，请按 F5 刷新。{0}", ex.Message);
        }
    }

    void StopUsage()
    {
        measuring?.Cancel();
        listing?.Dispose();
        listing = null;
        changes?.Dispose();
        changes = null;
    }

    void ResetUsage(bool force = false)
    {
        StopUsage();
        usage.Clear();
        if (!tabActive || Model.InBin || Model.InComputer || !IsLoaded || Model.Current.Length == 0 || Model.Searching) return;
        WatchListing();
        if (!preferences.AutoSize && !force)
        {
            if (showingUsage)
            {
                showingUsage = false;
                Model.SetUsage(Model.Folders.ToDictionary(e => e.Path, e => e with { Bytes = null, EmptyFolder = null, Detail = "" }));
            }
            return;
        }
        try
        {
            var path = Model.Current;
            var folderNames = Model.Folders.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var watcher = changes = new(path) { IncludeSubdirectories = true };
            var queue = DispatcherQueue;
            var dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool invalidateAll = false, queued = false;

            // Coalesce file bursts before crossing to the UI thread. Keep the queue
            // bounded even if the pane is busy or the watcher reports an overflow.
            async void Invalidate(string? relative)
            {
                lock (dirty)
                {
                    if (string.IsNullOrEmpty(relative) || dirty.Count >= 1024) invalidateAll = true;
                    else if (!invalidateAll)
                    {
                        int separator = relative.IndexOf(Path.DirectorySeparatorChar);
                        var name = separator < 0 ? relative : relative[..separator];
                        if (!folderNames.Contains(name)) return;
                        dirty.Add(name);
                    }
                    if (queued) return;
                    queued = true;
                }
                await Task.Delay(150).ConfigureAwait(false);
                queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (watcher != changes) return;
                    lock (dirty)
                    {
                        if (invalidateAll) usage.Clear();
                        else foreach (var name in dirty) usage.Remove(Path.Combine(path, name));
                        dirty.Clear();
                        queued = invalidateAll = false;
                    }
                    Measure();
                });
            }
            void Changed(object sender, FileSystemEventArgs e) => Invalidate(e.Name);
            changes.Created += Changed;
            changes.Deleted += Changed;
            changes.Changed += Changed;
            changes.Renamed += (_, e) => { Invalidate(e.Name); Invalidate(e.OldName); };
            changes.Error += (_, _) => Invalidate(null);
            changes.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Model.Error = ex.Message; }
        Measure();
    }

    async void Measure()
    {
        measuring?.Cancel();
        var request = measuring = new();
        var token = request.Token;
        try
        {
            await Task.Delay(150, token);
            if (Model.Searching) return;
            var pending = Model.Folders.Where(e => !usage.ContainsKey(e.Path)).ToArray();
            if (pending.Length == 0) return;
            Model.Status = F("正在计算 {0} 个文件夹…", pending.Length);
            bool allocated = preferences.Allocated;
            Entry[] sizes;
            await scans.WaitAsync(token);
            try
            {
                sizes = await Task.Run(() => pending.Select(e =>
                {
                    try
                    {
                        var info = FolderUsage.Read(e.Path, allocated, token);
                        return e with { Bytes = info.Bytes, EmptyFolder = info is { Files: 0, Directories: 0, Skipped: 0 },
                            Detail = F("{0} 文件 · {1} 子目录 · 跳过 {2} 项", info.Files, info.Directories, info.Skipped) };
                    }
                    catch (UnauthorizedAccessException) { return e with { Bytes = null, EmptyFolder = null, Detail = T("权限不足") }; }
                    catch (IOException) { return e with { Bytes = null, EmptyFolder = null, Detail = T("统计失败") }; }
                }).ToArray(), token);
            }
            finally { scans.Release(); }
            token.ThrowIfCancellationRequested();
            // A reset during a drag would release the pointer and discard the selection.
            while (boxPointer != null || dragRows != null || fileMenuOpen || interacting) await Task.Delay(75, token);
            foreach (var row in sizes) usage[row.Path] = row;
            var selected = SelectedRows().Select(e => e.Path).ToHashSet();
            showingUsage = true;
            Model.SetUsage(usage);
            if (selected.Count > 0) SelectMatching(row => selected.Contains(row.Path));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally { if (measuring == request) measuring = null; request.Dispose(); }
    }
}
