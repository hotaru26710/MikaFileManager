using Microsoft.UI.Xaml.Input;
using Mika.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    internal List<NavigationState> BackgroundTabs { get; } = [];

    internal async void OpenPaneTab(string path)
    {
        if (InUse || Model.Current.Length == 0) return;
        var old = Model.Snapshot();
        await Model.Restore(new(path, [], [], null));
        if (Model.Error.Length == 0) BackgroundTabs.Add(old);
    }

    internal async void SwitchPaneTab(NavigationState state, bool close = false)
    {
        if (InUse) return;
        var old = Model.Snapshot();
        await Model.Restore(state);
        if (Model.Error.Length != 0) return;
        BackgroundTabs.Remove(state);
        if (!close) BackgroundTabs.Add(old);
    }

    ManagerSettings preferences = new();
    CancellationTokenSource? measuring;
    FileSystemWatcher? changes;
    readonly Dictionary<string, Entry> usage = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim scans = new(2);
    bool subscribed;

    internal void Configure(ManagerSettings options)
    {
        ShowSizeBars = options.ShowSizeBars;
        preferences = options;
        if (!subscribed)
        {
            subscribed = true;
            Root.ActualThemeChanged += (_, _) =>
            {
                if (preview != null) preview.Background = Root.Background;
                RenderPreview();
            };
            Model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(Model.Heading)) ResetUsage();
                if (e.PropertyName == nameof(Model.Searching) && Model.Searching) StopUsage();
            };
            Unloaded += (_, _) => { StopUsage(); ClosePreview(); if (!interacting) ClearCatalogs(); FilesChanged -= OnTransfer; };
            Loaded += (_, _) => { FilesChanged -= OnTransfer; FilesChanged += OnTransfer; ResetUsage(); };
            if (IsLoaded) FilesChanged += OnTransfer;
        }
        ResetUsage();
    }

    CancellationTokenSource? refreshPending;
    async void OnTransfer(TransferSpec job)
    {
        if (!job.Destination.Equals(Model.Current, StringComparison.OrdinalIgnoreCase) &&
            !(job.Move && Path.GetDirectoryName(job.Source)?.Equals(Model.Current, StringComparison.OrdinalIgnoreCase) == true)) return;
        refreshPending?.Cancel();
        using var request = refreshPending = new();
        try
        {
            await Task.Delay(300, request.Token);
            if (IsLoaded && !Model.Searching && !InUse) await Model.RefreshCommand.ExecuteAsync(null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (request == refreshPending) refreshPending = null; }
    }

    void SortUsage(object sender, TappedRoutedEventArgs args) => Model.SortSize();
    void Recalculate(object sender, RightTappedRoutedEventArgs args) => ResetUsage(true);

    void StopUsage()
    {
        measuring?.Cancel();
        changes?.Dispose();
        changes = null;
    }

    void ResetUsage(bool force = false)
    {
        StopUsage();
        usage.Clear();
        if (!IsLoaded || Model.Current.Length == 0 || Model.Searching) return;
        if (!preferences.AutoSize && !force)
        {
            if (Model.Folders.Any(e => e.Detail.Length != 0))
                Model.SetUsage(Model.Folders.ToDictionary(e => e.Path, e => e with { Bytes = null, Detail = "" }));
            return;
        }
        try
        {
            var path = Model.Current;
            changes = new(path) { IncludeSubdirectories = true };
            void Changed(object sender, FileSystemEventArgs e) => DispatcherQueue.TryEnqueue(() =>
            {
                if (sender != changes) return;
                var first = Path.GetRelativePath(path, e.FullPath).Split(Path.DirectorySeparatorChar)[0];
                usage.Remove(Path.Combine(path, first));
                Measure();
            });
            changes.Created += Changed;
            changes.Deleted += Changed;
            changes.Changed += Changed;
            changes.Renamed += (s, e) => { Changed(s, e); Changed(s, new(WatcherChangeTypes.Deleted, path, e.OldName)); };
            changes.Error += (s, _) => DispatcherQueue.TryEnqueue(() => { if (changes == s) { usage.Clear(); Measure(); } });
            changes.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Model.Status = ex.Message; }
        Measure();
    }

    async void Measure()
    {
        measuring?.Cancel();
        var request = measuring = new();
        var token = request.Token;
        try
        {
            await Task.Delay(400, token);
            if (Model.Searching) return;
            var pending = Model.Folders.Where(e => !usage.ContainsKey(e.Path)).ToArray();
            if (pending.Length == 0) return;
            Model.Status = $"正在计算 {pending.Length} 个文件夹…";
            bool allocated = preferences.Allocated;
            await scans.WaitAsync(token);
            try
            {
                var sizes = await Task.Run(() => pending.Select(e =>
                {
                    try
                    {
                        var info = FolderUsage.Read(e.Path, allocated, token);
                        return e with { Bytes = info.Bytes, Detail = $"{info.Files} 文件 · {info.Directories} 子目录 · 跳过 {info.Skipped} 项" };
                    }
                    catch (UnauthorizedAccessException) { return e with { Bytes = null, Detail = "权限不足" }; }
                    catch (IOException) { return e with { Bytes = null, Detail = "统计失败" }; }
                }).ToArray(), token);
                token.ThrowIfCancellationRequested();
                foreach (var row in sizes) usage[row.Path] = row;
                var selected = Files.SelectedItems.Cast<Entry>().Select(e => e.Path).ToHashSet();
                Model.SetUsage(usage);
                foreach (var row in Model.Entries.Where(e => selected.Contains(e.Path))) Files.SelectedItems.Add(row);
            }
            finally { scans.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Model.Status = ex.Message; }
        finally { if (measuring == request) measuring = null; request.Dispose(); }
    }
}
