using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

static class StartupTiming
{
    static readonly List<(string Name, long Time)> points = [];
    public static void Mark(string name) => points.Add((name, Stopwatch.GetTimestamp()));

    public static void Report(Action<string> log, string mode, int run, DateTime? started = null)
    {
        if (points.Count == 0) return;
        Mark("ready");
        double elapsed = started.HasValue ? (DateTime.UtcNow - started.Value).TotalMilliseconds : 0;
        List<string> pairs = [];
        long last = points[0].Time;
        int stage = 0;
        foreach (var point in points)
        {
            var ms = stage == 0 && started != null
                ? elapsed - Stopwatch.GetElapsedTime(point.Time, points[^1].Time).TotalMilliseconds
                : Stopwatch.GetElapsedTime(last, point.Time).TotalMilliseconds;
            pairs.Add(FormattableString.Invariant($"{point.Name}{stage++}={ms:F2}"));
            last = point.Time;
        }
        log($"PROFILE {mode} run={run} " + string.Join(" ", pairs));
        points.Clear();
    }
}

public sealed partial class MainWindow
{
    async Task MeasureBrowser(string root, int iteration, Action<string> log)
    {
        using var process = Process.GetCurrentProcess();
        var started = process.StartTime.ToUniversalTime();
        var initial = Path.Combine(root, "launch-files");
        await CurrentSession!.Active.ProbeReady(initial, 1000);
        var launch = (DateTime.UtcNow - started).TotalMilliseconds;
        StartupTiming.Report(log, "startup", iteration, started);
        process.Refresh();
        log(FormattableString.Invariant($"BENCH startup run={iteration} ms={launch:F2} working={process.WorkingSet64} private={process.PrivateMemorySize64} threads={process.Threads.Count}"));
        var warm = Stopwatch.StartNew();
        if (File.Exists(Path.Combine(root, "measure-startup"))) StartupTiming.Mark("tab");
        AddTab(initial);
        var pane = CurrentSession!.Active;
        await pane.ProbeReady(initial, 1000);
        log(FormattableString.Invariant($"BENCH new-tab run={iteration} ms={warm.Elapsed.TotalMilliseconds:F2}"));
        StartupTiming.Report(log, "tab", iteration);
        if (File.Exists(Path.Combine(root, "measure-startup")))
        {
            for (int pass = 0; pass < 2; pass++)
            {
                var open = Stopwatch.StartNew();
                OpenSettings(this, new RoutedEventArgs());
                await pane.DrainInput();
                while (SettingsPage is not { IsLoaded: true, ActualWidth: > 0 } ||
                    SettingsBack.ActualHeight == 0 || ConcurrencyChoice.ActualWidth == 0)
                {
                    if (open.Elapsed.TotalSeconds > 10) throw new TimeoutException("settings not ready");
                    await Task.Delay(1);
                }
                if (ConcurrencyChoice.SelectedIndex != settings.TransferConcurrency - 1 ||
                    ThemeChoice.SelectedIndex != (int)settings.Theme) throw new Exception("settings stale");
                log(FormattableString.Invariant($"BENCH settings run={iteration} pass={pass} ms={open.Elapsed.TotalMilliseconds:F2}"));
                LeaveSettings(this, new RoutedEventArgs());
                await pane.ProbeReady(initial, 1000);
            }
        }
        else if (iteration == 6)
            await pane.ProbeLargeListing(initial, log);
    }
}

public sealed partial class BrowserPane
{
    internal Task DrainInput()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ready.SetResult()))
            throw new InvalidOperationException("dispatcher closed");
        return ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    async Task WaitForRow(int index, string folder, int count)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (Model.Idle && Model.Current == folder && Files.IsHitTestVisible && Files.Items.Count == count &&
                Files.ItemsPanelRoot is ItemsStackPanel panel && panel.FirstVisibleIndex <= index && index <= panel.LastVisibleIndex &&
                Files.ContainerFromIndex(index) is ListViewItem { ActualHeight: > 0, ContentTemplateRoot: Grid row } &&
                row.FindName("DisplayLabel") is TextBlock label && label.Text == Model.Entries[index].DisplayName(showExtensions)) return;
            if (clock.Elapsed.TotalSeconds > 15)
                throw new TimeoutException($"row {index} of {count}, got {Files.Items.Count} in {Model.Current}, {Model.Error}");
            await Task.Delay(1);
        }
    }

    internal async Task ProbeReady(string folder, int count)
    {
        await WaitForRow(0, folder, count);
        Files.SelectedIndex = 0;
        await DrainInput();
        if (!ReferenceEquals(Files.SelectedItem, Model.Entries[0]) || SelectedCount.Text.Length == 0)
            throw new Exception("selection not ready");
    }

    // Isolate the cost of subscribing to selection notifications, reading event
    // payloads or requesting SelectedItems. The end-to-end test keeps all handlers.
    internal async Task ProbeListSelection(string root, Action<string> log)
    {
        const int count = 10000;
        var rows = Enumerable.Range(0, count).Select(i => new Entry(Path.Combine(root, $"row{i:D6}.txt"), false, "", Bytes: 3)).ToArray();
        string[] modes = ["none", "listen", "event", "items", "legacy", "ranges"];
        for (int round = 0; round <= 6; round++)
        for (int position = 0; position < modes.Length; position++)
        {
            var mode = modes[(round + position) % modes.Length];
            bool ranged = mode == "ranges";
            var provider = new VisibleEntries();
            provider.Reset(rows);
            // Use a fresh control for each method. Changing ItemsSource alone
            // can retain selection-provider behavior from the preceding case.
            var list = new ListView { SelectionMode = ListViewSelectionMode.Extended,
                ItemsSource = ranged ? provider : new System.Collections.ArrayList(rows) };
            int calls = 0, payload = 0, selectedItems = 0;
            void Observe(object sender, SelectionChangedEventArgs args)
            {
                calls++;
                if (mode is "event" or "legacy") payload += (args.AddedItems?.Count ?? 0) + (args.RemovedItems?.Count ?? 0);
                if (mode is "items" or "legacy") selectedItems = Math.Max(selectedItems, list.SelectedItems.Count);
            }
            ListSurface.Children.Add(list);
            try
            {
                await DrainInput();
                if (list.Items.Count != count || !list.IsLoaded) throw new Exception("list failed to load");
                if (mode != "none") list.SelectionChanged += Observe;
                if (mode is "items" or "legacy") _ = list.SelectedItems.Count;
                var clock = Stopwatch.StartNew();
                list.SelectAll();
                await DrainInput();
                double select = clock.Elapsed.TotalMilliseconds;
                if (list.SelectedRanges.Sum(r => (int)r.Length) != count ||
                    ranged && provider.SelectionCount != count) throw new Exception("select all " + mode);
                clock.Restart();
                if (mode == "legacy") list.SelectedItems.Clear();
                else list.DeselectRange(new(0, count));
                await DrainInput();
                double clear = clock.Elapsed.TotalMilliseconds;
                if (list.SelectedRanges.Count != 0) throw new Exception("clear");
                log(FormattableString.Invariant($"BENCH method={mode} run={round} select={select:F2} clear={clear:F2} calls={calls} payload={payload} peak={selectedItems}"));
                if (mode != "none" && calls < 2 || mode is "items" or "legacy" && selectedItems != count ||
                    mode is "event" or "legacy" && payload != 2 * count)
                    throw new Exception("unexpected selection notifications " + mode);
            }
            finally
            {
                list.SelectionChanged -= Observe;
                ListSurface.Children.Remove(list);
            }
        }
    }

    internal async Task ProbeSelectionRanges(Action<string> log)
    {
        var rows = Model.Entries;
        var random = new Random(52);
        var expected = new bool[rows.Length];
        var test = new VisibleEntries();
        test.Reset(rows);
        for (int i = 0; i < 2500; i++)
        {
            int first = random.Next(rows.Length);
            int length = random.Next(1, rows.Length - first + 1);
            bool add = random.Next(2) != 0;
            var previous = test.GetSelectedRanges();
            var saved = previous.Select(r => (r.FirstIndex, r.LastIndex)).ToArray();
            if (add) test.SelectRange(new(first, (uint)length));
            else test.DeselectRange(new(first, (uint)length));
            Array.Fill(expected, add, first, length);
            if (test.SelectionCount != expected.Count(e => e) ||
                !test.SelectedRows().SequenceEqual(rows.Where((_, index) => expected[index])) ||
                !saved.SequenceEqual(previous.Select(r => (r.FirstIndex, r.LastIndex))) ||
                Enumerable.Range(0, rows.Length).Any(index => test.IsSelected(index) != expected[index]))
                throw new Exception($"selection mismatch at operation {i}");
        }
        test.Reset([]);
        if (test.SelectionCount != 0 || test.FirstSelected != null) throw new Exception("stale selection on reset");

        await WaitForRow(0, Model.Current, rows.Length);
        void CheckRow(int index, bool selected)
        {
            if (Files.ContainerFromIndex(index) is not ListViewItem { ContentTemplateRoot: Grid grid } item ||
                selected != item.IsSelected || selected != (grid.Children[0].Opacity == 1))
                throw new Exception($"selection highlight {index}={selected}");
        }
        ClearSelection();
        Files.SelectRange(new(0, 5));
        Files.DeselectRange(new(2, 2));
        Files.SelectRange(new(8, 1));
        await DrainInput();
        if (!SelectedRows().SequenceEqual(new[] { rows[0], rows[1], rows[4], rows[8] }) ||
            Files.SelectedIndex != 0 || SelectedCount.Text.Length == 0)
            throw new Exception("disjoint selection");
        CheckRow(0, true);
        CheckRow(2, false);
        InvertSelection();
        await DrainInput();
        CheckRow(0, false);
        CheckRow(2, true);
        if (listingRows.SelectionCount != rows.Length - 4) throw new Exception("invert");
        for (int i = 0; i < 6; i++) CheckRow(i, i == 2 || i == 3 || i == 5);
        int ordinal = 0;
        SelectMatching(_ => (ordinal++ & 1) == 0);
        await DrainInput();
        if (listingRows.SelectionCount != (rows.Length + 1) / 2 || Files.SelectedIndex != 0 ||
            !SelectedRows().SequenceEqual(rows.Where((_, i) => i % 2 == 0)))
            throw new Exception("multi-range publication");
        for (int i = 0; i < 6; i++) CheckRow(i, i % 2 == 0);
        SetView(1);
        await Task.Delay(140);
        SetView(0);
        await WaitForRow(0, Model.Current, rows.Length);
        if (!SelectedRows().SequenceEqual(rows.Where((_, i) => i % 2 == 0)))
            throw new Exception("multi-range across view modes");
        for (int i = 0; i < 6; i++) CheckRow(i, i % 2 == 0);
        Files.SelectAll();
        Files.ScrollIntoView(rows[^1], ScrollIntoViewAlignment.Leading);
        await WaitForRow(rows.Length - 1, Model.Current, rows.Length);
        CheckRow(rows.Length - 1, true);
        ClearSelection();
        await DrainInput();
        CheckRow(rows.Length - 1, false);
        if (SelectedCount.Text.Length != 0 || Files.SelectedIndex != -1 || listingRows.FirstSelected != null)
            throw new Exception("stale summary after clearing");
        Files.ScrollIntoView(rows[0], ScrollIntoViewAlignment.Leading);
        await WaitForRow(0, Model.Current, rows.Length);
        log("2500 range edits, split/invert, recycled highlights, status and reset OK");
    }

    internal async Task ProbeLargeListing(string original, Action<string> log)
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "items-" + Guid.NewGuid().ToString("N")));
        int generated = 0;
        string PathAt(int index) => Path.Combine(directory.FullName, $"item{index:D6}.txt");
        try
        {
            foreach (int count in new[] { 10000, 100000 })
            {
                await Task.Run(() =>
                {
                    for (; generated < count; generated++)
                        File.Open(PathAt(generated), FileMode.CreateNew).Dispose();
                });
                log($"BEGIN listing {count}");
                for (int round = 0; round < 4; round++)
                {
                    long before = GC.GetTotalAllocatedBytes();
                    var clock = Stopwatch.StartNew();
                    await Model.Navigate(directory.FullName);
                    double loaded = clock.Elapsed.TotalMilliseconds;
                    await ProbeReady(directory.FullName, count);
                    double ready = clock.Elapsed.TotalMilliseconds;
                    log(FormattableString.Invariant($"BENCH listing items={count} run={round} model={loaded:F2} ready={ready:F2} allocated={GC.GetTotalAllocatedBytes() - before}"));
                    ClearSelection();
                    await DrainInput();
                    var jumps = new List<double>();
                    int realized = 0;
                    foreach (var index in new[] { count - 1, count / 3, count / 2, 0, count - 10, 55, count - 20, 0 })
                    {
                        clock.Restart();
                        Files.ScrollIntoView(Model.Entries[index], ScrollIntoViewAlignment.Leading);
                        await WaitForRow(index, directory.FullName, count);
                        await DrainInput();
                        jumps.Add(clock.Elapsed.TotalMilliseconds);
                        realized = Math.Max(realized, Files.ItemsPanelRoot.Children.Count);
                    }
                    jumps.Sort();
                    if (realized >= count) throw new Exception("lost virtualization");
                    log(FormattableString.Invariant($"BENCH jump items={count} run={round} median={(jumps[3] + jumps[4]) / 2:F2} max={jumps[^1]:F2} realized={realized}"));
                    clock.Restart();
                    Files.SelectAll();
                    await DrainInput();
                    var selected = clock.Elapsed.TotalMilliseconds;
                    if (listingRows.SelectionCount != count) throw new Exception("select all");
                    clock.Restart();
                    var rows = SelectedRows();
                    double snapshot = clock.Elapsed.TotalMilliseconds;
                    if (rows.Length != count || !rows.SequenceEqual(Model.Entries)) throw new Exception("selection snapshot");
                    clock.Restart();
                    ClearSelection();
                    await DrainInput();
                    log(FormattableString.Invariant($"BENCH selection items={count} run={round} select={selected:F2} snapshot={snapshot:F2} clear={clock.Elapsed.TotalMilliseconds:F2}"));
                    clock.Restart();
                    Model.Filter = "00000";
                    await DrainInput();
                    double filter = clock.Elapsed.TotalMilliseconds;
                    if (Files.Items.Count != 10) throw new Exception("filter");
                    Model.Filter = "";
                    await WaitForRow(0, directory.FullName, count);
                    using var process = Process.GetCurrentProcess();
                    log(FormattableString.Invariant($"BENCH filter items={count} run={round} ms={filter:F2} working={process.WorkingSet64} private={process.PrivateMemorySize64}"));
                    await Model.Navigate(original);
                    await WaitForRow(0, original, 1000);
                }
            }
        }
        finally
        {
            if (Model.Current == directory.FullName) await Model.Navigate(original);
            await Task.Run(() =>
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("changed benchmark directory");
                for (int i = 0; i < generated; i++)
                {
                    var file = new FileInfo(PathAt(i));
                    if (file.Length > 0 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("changed fixture");
                    file.Delete();
                }
                directory.Delete();
            });
        }
    }
}
