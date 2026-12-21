using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Mika.Core;
using Windows.ApplicationModel.DataTransfer;

namespace Mika;

public sealed partial class MainWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    async void ProbeTransfers(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= ProbeTransfers;
        bool awaitWindowClose = false;
        string root = AppContext.BaseDirectory;
        bool recycle = !File.Exists(Path.Combine(root, "skip-recycle-bin"));
        void Log(string text) => File.AppendAllText(Path.Combine(root, "probe.log"), text + Environment.NewLine);
        Application.Current.UnhandledException += (_, e) => Log("Unhandled: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("Fatal: " + e.ExceptionObject);
        static void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
        static async Task Wait(Func<bool> ready, string hint)
        {
            for (int i = 0; i < 300; i++)
            {
                if (ready()) return;
                await Task.Delay(30);
            }
            throw new TimeoutException(hint);
        }
        try
        {
            var pane = CurrentSession!.Active;
            var browserMarker = Path.Combine(root, "measure-browser");
            if (File.Exists(browserMarker))
            {
                int iteration = int.Parse(File.ReadAllText(browserMarker));
                await MeasureBrowser(root, iteration, Log);
                Log($"PASS browser {iteration}");
                return;
            }
            await Wait(() => pane.Model.Idle && pane.Model.Current.Length > 0, "startup");
            if (File.Exists(Path.Combine(root, "measure-list-selection")))
            {
                await pane.ProbeListSelection(root, Log);
                Log("PASS");
                return;
            }
            if (File.Exists(Path.Combine(root, "measure-batch")))
            {
                await pane.ProbeBatch(root, Log);
                Log("PASS");
                return;
            }
            if (File.Exists(Path.Combine(root, "measure-selection")))
            {
                await pane.ProbeSelection(root, Log);
                Log("PASS");
                return;
            }
            if (File.Exists(Path.Combine(root, "compare-explorer")))
            {
                await pane.CompareExplorer(Log);
                Log("PASS");
                return;
            }
            await ProbeSearch(pane, root, Log);
            var folder = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(root, "outgoing")).FullName;
            var file = Path.Combine(folder, "one.txt");
            var other = Path.Combine(folder, "two.txt");
            File.WriteAllText(file, "data");
            File.WriteAllText(other, "two");
            File.WriteAllText(Path.Combine(target, "one.txt"), "old");
            foreach (int width in new[] { 1220, 470 })
            {
                AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(width * Root.XamlRoot.RasterizationScale), 690));
                ApplyTheme(width == 470 ? ManagerTheme.Dark : ManagerTheme.Light);
                await Task.Delay(180);
                OpenSettings(this, args);
                FillSettings(new() { NameConflict = Conflict.Ask, ConfirmRecycle = true });
                await Task.Delay(180);
                Check(ConflictChoice.ActualWidth > 0 && ConflictChoice.SelectedIndex == 2 &&
                    ConcurrencyChoice.ActualWidth == ConflictChoice.ActualWidth && ConcurrencyChoice.SelectedIndex == 1 &&
                    ConfirmRecycle.IsChecked == true, "settings");
                Log($"width={Root.ActualWidth} theme={Root.ActualTheme} policy={ConflictChoice.ActualWidth}");
                LeaveSettings(this, args);
            }
            var blocked = new TransferJob(new(file, target, false, Conflict.Ask, true, 0));
            var free = new TransferJob(new(other, target, false, Conflict.Ask, true, 0));
            pane.SetConcurrency(1);
            var completion = pane.QueueJobs([blocked, free]);
            await Wait(() => free.State == "完成" && blocked.State == "等待选择", "conflict stalled queue");
            Check(!pane.InUse && TransferNotice.Visibility == Visibility.Visible, "pane locked or notice missing");
            await pane.Model.Navigate(folder);
            Check(pane.Model.Entries.Length == 2, "navigation");
            DismissNotice(this, args);
            Check(BrowserPane.Jobs.Contains(blocked), "lost pending conflict");
            ExpandQueue();
            await Wait(() => taskRows.Count > 0, "no visible rows");
            Check(Details.ActualWidth <= Root.ActualWidth, "queue overflow");
            CollapseQueue();
            ShowAttention(blocked);
            HandleNotice(this, args);
            Check((await completion).All(ok => ok), "keep both");
            Check(File.ReadAllText(Path.Combine(target, "one.txt")) == "old" &&
                File.ReadAllText(Path.Combine(target, "one (2).txt")) == "data", "content changed");
            Log("conflict, navigation, dismissal, keep both OK");
            var batch = Enumerable.Range(0, 500).Select(_ => new TransferJob(blocked.Spec) { State = "待确认恢复" }).ToArray();
            foreach (var row in batch) BrowserPane.Jobs.Add(row);
            ExpandQueue();
            await Task.Delay(600);
            Check(taskRows.Count is > 0 and < 50, "virtualization");
            Log($"queue={batch.Length} realized={taskRows.Count}");
            CollapseQueue();
            BrowserPane.Jobs.Clear();
            await Task.Delay(250);
            var failure = new TransferJob(new(file, target, false, Conflict.KeepBoth, true, 0));
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(!(await pane.QueueJobs([failure]))[0], "locked copy succeeded");
            Check(noticeJob == failure, "missing failure");
            HandleNotice(this, args);
            await Wait(() => BrowserPane.Jobs.Count == 0, "retry");
            Check(File.Exists(Path.Combine(target, "one (3).txt")), "retry output");
            var swapped = new TransferJob(new(other, target, true, Conflict.Ask, true, 0));
            var movement = pane.QueueJobs([swapped]);
            await Wait(() => noticeJob == swapped && swapped.State == "等待选择", "waiting for replacement test");
            File.Move(other, other + ".old");
            File.WriteAllText(other, "replacement");
            HandleNotice(this, args);
            Check(!(await movement)[0] && swapped.State == "失败", "moved a replacement");
            Check(noticeJob == swapped && NoticeAction.Visibility == Visibility.Collapsed,
                "unsafe retry after replacement");
            Check(File.ReadAllText(other) == "replacement", "source replacement lost");
            pane.RemoveJob(swapped);
            DismissNotice(this, args);
            File.Delete(other);
            File.Move(other + ".old", other);
            Log("replacement blocked OK");
            await pane.ProbeCutReplacement(root);
            DismissNotice(this, args);
            Log("cut replacement blocked before paste OK");
            Log("retry OK");
            await Wait(() => pane.Model.Idle, "refresh");
            await pane.ProbeDeleteGuard(root, async (operation, count, change) =>
            {
                await Wait(() => OpenDialog()?.Content is TextBlock || operation.IsCompleted, "deletion review");
                if (operation.IsCompleted)
                {
                    await operation;
                    throw new Exception($"Delete ended before confirmation count={count} status={pane.Model.Status} error={pane.Model.Error}");
                }
                var reviewDelete = OpenDialog()!;
                Check(reviewDelete.DefaultButton == ContentDialogButton.Close, "unsafe delete default");
                if (count > 1)
                    Check(((TextBlock)reviewDelete.Content).Text.Contains(F("含子项共 {0:N0} 项", count)), "missing tree count");
                change();
                await Accept(reviewDelete);
            });
            DismissNotice(this, args);
            Log("delete preflight canceled, permanent and recycle review block late replacements OK");
            if (recycle)
            {
                await pane.ProbeProtectedCancel(root);
                Log("protected delete shows backup progress and stops before Shell submission OK");
                await pane.ProbeDeletion(file);
                Check(!File.Exists(file), "recycle");
                Check(feedbackUndo != null && UndoButton.Visibility == Visibility.Visible, "no undo action");
                var undo = feedbackUndo!;
                HideFeedback();
                await undo();
                Check(File.ReadAllText(file) == "data", "undo recycle");
                Log("delete and undo OK");
                await Wait(() => pane.Model.Idle, "wait after undo");
            }
            else Log("SKIP recycle bin integration");
            await pane.ProbeDrag(file, target);
            await Wait(() => File.Exists(Path.Combine(target, "one.txt.lnk")), "internal shortcut drop");
            Check(ShellLink.Target(Path.Combine(target, "one.txt.lnk")) == file, "wrong shortcut target");
            await Wait(() => File.Exists(Path.Combine(target, "one (4).txt")), "internal copy drop");
            Check(File.ReadAllText(file) == "data", "drag changed source");
            Log("internal drag payload OK");
            await Wait(() => BrowserPane.Jobs.Count == 0 && pane.Model.Idle, "before move");
            Check(await pane.ProbeMove(file, target), "move failed");
            await Wait(() => feedbackUndo != null && pane.Model.Idle, "move undo unavailable");
            Check(File.Exists(Path.Combine(target, "one (5).txt")), "numbered move");
            var undoMove = feedbackUndo!;
            HideFeedback();
            await undoMove();
            Check(File.ReadAllText(file) == "data" && File.ReadAllText(Path.Combine(target, "one.txt")) == "old",
                "move undo content");
            Log("numbered move undo OK");
            await pane.ProbeBatchRename(root);
            Log("rename stop, late conflict, partial undo, redo and multi-selection OK");
            var renameTask = pane.ProbeBatchDialog();
            await Wait(() => OpenDialog()?.Content is StackPanel, "batch rename dialog");
            var renameDialog = OpenDialog()!;
            var renameContent = (StackPanel)renameDialog.Content;
            var pattern = renameContent.Children.OfType<TextBox>().First();
            var renamePreview = renameContent.Children.OfType<ListView>().Single();
            await Wait(() => renamePreview.Items.Count == 3 && renameDialog.IsPrimaryButtonEnabled, "batch preview");
            pattern.Text = "{name}";
            await Wait(() => renamePreview.Items.Count == 3 && !renameDialog.IsPrimaryButtonEnabled, "unchanged template");
            pattern.Text = "CON";
            await Wait(() => renamePreview.Items.Count == 0 && !renameDialog.IsPrimaryButtonEnabled, "rejected template");
            pattern.Text = "old-{name}";
            pattern.Text = "done-{name}";
            await Wait(() => renameDialog.IsPrimaryButtonEnabled && renamePreview.Items.Count == 3 &&
                renamePreview.Items.Cast<RenameStep>().All(s => Path.GetFileName(s.Target).StartsWith("done-")), "last template");
            await Accept(renameDialog);
            await renameTask;
            Log("batch rename dialog, no-op, invalid and superseded template, commit OK");
            await pane.ProbeArchive(root);
            Log("ZIP inline name, progress, cancellation, verified publication and selection OK");
            await pane.ProbeInlineRename(root);
            Log("inline rename, reserved leaf, collision, changed source, literal braces, blur and replay OK");
            if (recycle)
            {
                await pane.ProbePartialCopyUndo(root);
                DismissNotice(this, args);
                Log("copy undo interruption splits the history, redo only restores the recycled subset OK");
                await pane.ProbeDeletionLogFailure(root);
                HideFeedback();
                DismissNotice(this, args);
                Log("history write failure preserves delete undo and copy redo OK");
                await pane.ProbeCopyUndo(root);
                Log("cancel copy verification, keep selection, undo, redo, repeat and protect edited copy OK");
            }
            else Log("SKIP recycle bin integration");
            await Wait(() => pane.Model.Idle, "before destination");
            var chosen = Directory.CreateDirectory(Path.Combine(root, "chosen")).FullName;
            await pane.ProbeDestination(file, chosen);
            await Wait(() => File.Exists(Path.Combine(chosen, "one.txt")) && BrowserPane.Jobs.Count == 0, "destination copy");
            Check(File.ReadAllText(file) == "data", "source lost when copying");
            Log("inline destination navigation, cancellation and commit OK");
            await Wait(() => !pane.InUse && pane.Model.Idle, "before navigation");
            await pane.ProbeNavigation(root, Log);
            await pane.ProbeStopNavigation(root, Log);
            await pane.ProbeGrouping(root, Log);
            await pane.ProbeSelectionRanges(Log);
            await pane.ProbeCutFeedback();
            Log("cut icons in details and tiles, recycled rows, cancellation and supersession OK");
            await pane.ProbeProperties(root, Log);
            await pane.ProbeVersions(root, Log);
            await Wait(() => !pane.InUse && pane.Model.Idle, "before compare");
            var left = Directory.CreateDirectory(Path.Combine(root, "compare-left")).FullName;
            var right = Directory.CreateDirectory(Path.Combine(root, "compare-right")).FullName;
            var reviewed = Path.Combine(right, "match.txt");
            File.WriteAllText(Path.Combine(left, "match.txt"), "new");
            File.WriteAllText(reviewed, "original");
            File.WriteAllText(Path.Combine(left, "missing.txt"), "missing");
            await pane.Model.Navigate(left);
            ToggleSplit(this, args);
            var session = CurrentSession!;
            await Wait(() => session.Right?.Model.Idle == true, "opening second pane");
            await session.Right!.Model.Navigate(right);
            static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
            {
                yield return parent;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                    foreach (var item in Descendants(VisualTreeHelper.GetChild(parent, i))) yield return item;
            }
            static void Invoke(Button button) =>
                ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
            ContentDialog? OpenDialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                .Where(p => p.Child != null).SelectMany(p => Descendants(p.Child)).OfType<ContentDialog>().FirstOrDefault();
            static async Task Accept(ContentDialog dialog)
            {
                Button? Primary() => Descendants(dialog).OfType<Button>().FirstOrDefault(b => b.Name == "PrimaryButton");
                await Wait(() => Primary() is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 }, "primary button");
                Invoke(Primary()!);
            }
            Compare(session);
            await Wait(() => OpenDialog()?.Content is StackPanel, "comparison dialog");
            var dialog = OpenDialog()!;
            var options = (StackPanel)dialog.Content;
            var list = options.Children.OfType<ListView>().Single();
            Invoke(options.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single());
            await Wait(() => list.Items.Count == 2, "comparison results");
            list.SelectedIndex = list.Items.IndexOf(list.Items.Cast<Difference>().Single(d => d.Right == null));
            Check(dialog.PrimaryButtonText == T("复制"), "new files require extra confirmation");
            list.SelectAll();
            Check(dialog.PrimaryButtonText == T("查看复制计划"), "no review for replacement");
            await Accept(dialog);
            await Wait(() => OpenDialog()?.Content is ListView, "review dialog");
            var review = OpenDialog()!;
            Check(((ListView)review.Content).Items.Count == 1 && review.DefaultButton == ContentDialogButton.Close,
                "review list or default button");
            await Accept(review);
            await Wait(() => BrowserPane.Jobs.Count == 0 && File.Exists(Path.Combine(right, "missing.txt")) &&
                File.Exists(reviewed) && File.ReadAllText(reviewed) == "new", "confirmed comparison");
            Log("reviewed comparison and missing files OK");
            var groupSource = Directory.CreateDirectory(Path.Combine(root, "group-source")).FullName;
            var groupTarget = Directory.CreateDirectory(Path.Combine(root, "group-target")).FullName;
            TransferJob Ask(string name, bool exists)
            {
                var path = Path.Combine(groupSource, name);
                File.WriteAllText(path, "new");
                if (exists) File.WriteAllText(Path.Combine(groupTarget, name), "old");
                return new TransferJob(new(path, groupTarget, false, Conflict.Ask, true, 0));
            }
            var first = Ask("first", true);
            var paused = Ask("paused", true);
            var last = Ask("last", true);
            var regular = Ask("regular", false);
            paused.Running.Reset();
            var grouped = pane.QueueJobs([first, paused, last, regular]);
            await Wait(() => noticeJob == first && paused.State == "运行" && last.State == "排队", "group prompt");
            Check(NoticeBatch.Visibility == Visibility.Visible && NoticeBatch.IsChecked != true,
                "batch default changed");
            var singleJob = Ask("unrelated", true);
            var single = pane.QueueJobs([singleJob]);
            NoticeBatch.IsChecked = true;
            SkipNotice(this, args);
            paused.Running.Set();
            Check((await grouped).SequenceEqual(new[] { false, false, false, true }), "group skip");
            Check(File.ReadAllText(Path.Combine(groupTarget, "regular")) == "new" && Directory.GetFiles(groupTarget).Length == 5,
                "skip touched unrelated files");
            await Wait(() => noticeJob == singleJob, "choice leaked into next batch");
            Check(NoticeBatch.Visibility == Visibility.Collapsed && NoticeBatch.IsChecked != true, "single batch checkbox");
            SkipNotice(this, args);
            Check(!(await single)[0], "unrelated skip");
            var copies = Enumerable.Range(1, 24).Select(i => Ask("many" + i, true)).ToArray();
            var many = pane.QueueJobs(copies);
            await Wait(() => copies.All(j => j.State == "等待选择"), "queued conflicts");
            Check(BrowserPane.PendingJobCount == copies.Length, "pending count");
            NoticeBatch.IsChecked = true;
            HandleNotice(this, args);
            Check((await many).All(ok => ok) && BrowserPane.Jobs.Count == 0, "group keep both");
            Check(copies.All(job => File.ReadAllText(job.ResultPath!) == "new" &&
                File.ReadAllText(Path.Combine(groupTarget, Path.GetFileName(job.Spec.Source))) == "old"),
                "batch changed an original");
            var originalName = Path.Combine(groupTarget, "incoming.txt");
            var occupied = Path.Combine(groupTarget, "incoming (3).txt");
            File.WriteAllText(originalName, "first");
            File.WriteAllText(occupied, "reserved");
            var sameName = Enumerable.Range(1, 32).Select(i =>
            {
                var folder = Directory.CreateDirectory(Path.Combine(groupSource, $"from-{i}"));
                var source = Path.Combine(folder.FullName, "incoming.txt");
                File.WriteAllText(source, $"data-{i}");
                return new TransferJob(new(source, groupTarget, false, Conflict.KeepBoth, true, 0));
            }).ToArray();
            pane.SetConcurrency(4);
            Check((await pane.QueueJobs(sameName)).All(ok => ok), "parallel numbered copies");
            pane.SetConcurrency(1);
            Check(sameName.Select(j => j.ResultPath).Distinct().Count() == sameName.Length &&
                sameName.All(j => File.ReadAllText(j.ResultPath!) == File.ReadAllText(j.Spec.Source)) &&
                File.ReadAllText(originalName) == "first" && File.ReadAllText(occupied) == "reserved" &&
                File.Exists(Path.Combine(groupTarget, "incoming (2).txt")) &&
                File.Exists(Path.Combine(groupTarget, "incoming (34).txt")), "incorrect numbered copies");
            Log("four concurrent workers preserve 32 distinct incoming files and both existing names OK");
            var stuck = Ask("dismiss", true);
            var future = Ask("waiting", true);
            var removed = Ask("canceled", true);
            future.Running.Reset();
            var hidden = pane.QueueJobs([stuck, future, removed]);
            await Wait(() => noticeJob == stuck && future.State == "运行", "dismiss first conflict");
            DismissNotice(this, args);
            pane.RemoveJob(removed);
            future.Running.Set();
            await Wait(() => future.State == "等待选择", "dismissed batch stalled");
            Check(noticeJob == null && BrowserPane.PendingJobCount == 2, "dismissed batch appeared again");
            ShowAttention(stuck);
            NoticeBatch.IsChecked = true;
            SkipNotice(this, args);
            Check(!(await hidden).Any(ok => ok) && BrowserPane.PendingJobCount == 0, "canceled batch");
            Log("batch skip, running and queued conflicts, independent prompts, keep both, dismissal OK");
            Check(Path.GetFullPath(SettingsPath).StartsWith(root, StringComparison.OrdinalIgnoreCase), "profile isolation");
            ParallelCount.SelectedIndex = 2;
            Check(ManagerSettings.Load(SettingsPath).TransferConcurrency == 3, "queue setting persistence");
            MikaApplication.OpenWindow(groupSource);
            var additional = MikaApplication.WindowsOpen.Single(w => w != this);
            await Wait(() => additional.Root.IsLoaded && additional.CurrentSession?.Active.Model.Idle == true, "second window");
            Check(additional.ParallelCount.SelectedIndex == 2, "new window concurrency");
            additional.ParallelCount.SelectedIndex = 3;
            Check(ParallelCount.SelectedIndex == 3, "queue setting not synchronized");
            OpenSettings(this, args);
            Check(ConcurrencyChoice.SelectedIndex == 3, "settings form concurrency");
            ConcurrencyChoice.SelectedIndex = 0;
            SaveSettings(this, args);
            Check(ManagerSettings.Load(SettingsPath).TransferConcurrency == 1 &&
                additional.ParallelCount.SelectedIndex == 0 && ParallelCount.SelectedIndex == 0, "settings save");
            additional.Close();
            await Wait(() => MikaApplication.WindowsOpen.Count == 1, "close second window");
            for (int i = 0; i < 3; i++)
            {
                MikaApplication.OpenWindow(groupSource);
                var transient = MikaApplication.WindowsOpen.Single(w => w != this);
                await Wait(() => transient.Root.IsLoaded && transient.CurrentSession?.Active.Model.Idle == true,
                    "transient window");
                transient.ApplyTheme(i % 2 == 0 ? ManagerTheme.Dark : ManagerTheme.Light);
                transient.Close();
                await Wait(() => MikaApplication.WindowsOpen.Count == 1, "transient close");
            }
            Log("settings persistence, cross-window concurrency and theme teardown OK");
            void RequestClose() => Check(PostMessageW(Handle, 0x10, 0, 0), "WM_CLOSE");
            var stopped = Ask("manual-pause", false);
            stopped.Running.Reset();
            var stopBatch = pane.QueueJobs([stopped]);
            await Wait(() => stopped.State == "运行", "pause at close");
            RequestClose();
            await Wait(() => expanded && FeedbackToast.Visibility == Visibility.Visible, "paused task hidden at close");
            HideFeedback();
            CollapseQueue();
            pane.RemoveJob(stopped);
            Check(!(await stopBatch)[0], "cancel paused transfer");
            var editing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var edit = pane.Model.ModifyAsync(() => editing.Task);
            Check(Browser.HasPendingEdits, "pending edit");
            RequestClose();
            await Wait(() => CloseStrip.Visibility == Visibility.Visible, "close during edit");
            KeepOpen(this, args);
            editing.SetResult();
            Check(await edit, "simulated edit failed");
            await Task.Delay(200);
            Check(CloseStrip.Visibility == Visibility.Collapsed && MikaApplication.WindowsOpen.Contains(this), "keep open");
            var gated = Ask("closing", true);
            var delayed = Ask("delay-copy", false);
            File.WriteAllBytes(delayed.Spec.Source, new byte[1024 * 1024]);
            var slow = new TransferJob(delayed.Spec with { LimitMiB = 1 });
            var beforeExit = pane.QueueJobs([slow, gated]);
            await Wait(() => slow.Bytes > 0, "copy before conflict");
            RequestClose();
            await Wait(() => CloseStrip.Visibility == Visibility.Visible, "deferred window close");
            await Wait(() => noticeJob == gated && CloseStrip.Visibility == Visibility.Collapsed, "new conflict canceled close");
            SkipNotice(this, args);
            Check((await beforeExit).SequenceEqual(new[] { true, false }), "close interrupted a batch");
            Log("paused close, keep open, new conflict cancels close OK");
            var journalPath = Path.Combine(root, "Mika", "transfers.json");
            await BrowserPane.FlushJobsAsync();
            var unsaved = Ask("blocked-save", true);
            Task<bool[]> waitingForSave;
            using (File.Open(journalPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                waitingForSave = pane.QueueJobs([unsaved]);
                await Wait(() => unsaved.State == "等待选择" && pane.Model.Error.Length > 0, "locked journal");
                await Task.Delay(500);
                RequestClose();
                await Wait(() => CloseStrip.Visibility == Visibility.Visible &&
                    DiscardQueue.Visibility == Visibility.Visible, "silent loss of queue on close");
                KeepOpen(this, args);
            }
            await BrowserPane.FlushJobsAsync();
            Check(new TransferJournal(journalPath).Load().Single().Spec.Source == unsaved.Spec.Source,
                "pending job not persisted after retry");
            HideFeedback();
            pane.DecideConflict(unsaved, Conflict.Skip);
            Check(!(await waitingForSave)[0], "unsaved job lost");
            Log("locked journal keeps window open and retries safely OK");
            var lastWrite = new TransferJob(slow.Spec with { Source = Path.Combine(groupSource, "final.bin"),
                SourceId = null, DestinationId = null });
            var bytes = new byte[1024 * 1024];
            new Random(919).NextBytes(bytes);
            File.WriteAllBytes(lastWrite.Spec.Source, bytes);
            _ = pane.QueueJobs([lastWrite]);
            await Wait(() => lastWrite.Bytes > 0, "last write");
            Closed += (_, _) =>
            {
                if (lastWrite.State != "完成" || BrowserPane.NeedsJobSave || BrowserPane.HasFileWork ||
                    !File.ReadAllBytes(Path.Combine(groupTarget, "final.bin")).SequenceEqual(bytes))
                {
                    Log("closed before final publication or journal save");
                    return;
                }
                Log("last-window WM_CLOSE waits for publication and journal OK");
                Log("PASS");
            };
            awaitWindowClose = true;
            RequestClose();
        }
        catch (Exception ex) { awaitWindowClose = false; Log(ex.ToString()); }
        finally { if (!awaitWindowClose) Close(); }
    }
}

public sealed partial class BrowserPane
{
    internal async Task ProbeNavigation(string root, Action<string> log)
    {
        var a = Directory.CreateDirectory(Path.Combine(root, "navigation-a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(root, "navigation-b")).FullName;
        await Task.Run(() =>
        {
            for (int i = 0; i < 240; i++)
                File.WriteAllText(Path.Combine(a, $"item{i:000}"), "demo");
        });
        await Model.Navigate(a);
        Model.Filter = "item";
        Model.SetConditions(false, 1, null);
        await Task.Delay(180);
        Files.SelectRange(new(144, 2));
        Files.SelectRange(new(149, 1));
        Files.ScrollIntoView(Model.Entries[140], ScrollIntoViewAlignment.Leading);
        await Task.Delay(200);
        var original = CaptureListing(true) ?? throw new Exception("empty position");
        if (original.Selected.Count != 3 || original.Top == null)
            throw new Exception("selection or scroll not realized");
        async Task Check(string stage)
        {
            await Task.Delay(250);
            var restored = CaptureListing(false);
            if (restored == null || !original.Selected.SetEquals(restored.Selected) ||
                restored.Top != original.Top || Model.Filter != "item" || !Model.HasConditions)
                throw new Exception($"{stage} got {restored?.Selected.Count} rows at {restored?.Top} expected {original.Top}");
        }
        File.WriteAllText(Path.Combine(a, "item-early"), "demo");
        await Model.RefreshCommand.ExecuteAsync(null);
        await Check("refresh");
        await Model.Navigate(b);
        await Model.BackCommand.ExecuteAsync(null);
        await Check("back");
        await Model.ForwardCommand.ExecuteAsync(null);
        if (listingRows.SelectionCount != 0 || Model.Filter.Length > 0) throw new Exception("leaked selection");
        await Model.BackCommand.ExecuteAsync(null);
        await Check("second visit");
        await Model.SortAsync("Name");
        if (!original.Selected.SetEquals(SelectedRows().Select(e => e.Path))) throw new Exception("lost selection on sort");
        File.Delete(Path.Combine(a, "item145"));
        await Model.RefreshCommand.ExecuteAsync(null);
        if (SelectedRows().Length != 2 || SelectedRows().Any(e => !File.Exists(e.Path)))
            throw new Exception("removed row stayed selected");
        log($"refresh, history and sort preserve visible selection at {Path.GetFileName(original.Top)} OK");
    }

    internal async Task ProbeStopNavigation(string root, Action<string> log)
    {
        using (var menuCancel = systemMenuRequest = new CancellationTokenSource())
        {
            SetTabActive(false);
            SetTabActive(true);
            if (!menuCancel.IsCancellationRequested) throw new Exception("late system menu on inactive tab");
        }
        using (var menuCancel = systemMenuRequest = new CancellationTokenSource())
        {
            var selected = SelectedRows().Select(e => e.Path).ToHashSet();
            ClearSelection();
            if (!menuCancel.IsCancellationRequested) throw new Exception("late system menu after selection change");
            SelectMatching(row => selected.Contains(row.Path));
        }
        systemMenuRequest = null;
        var menuSelection = SelectedRows();
        ShowSystemMenu(menuSelection, false);
        if (!CancelSystemMenu()) throw new Exception("system menu did not start");
        for (int i = 0; i < 150 && systemMenuRequest != null; i++) await Task.Delay(20);
        if (systemMenuRequest != null || !menuSelection.SequenceEqual(SelectedRows()))
            throw new Exception("canceled system menu not released");
        log("late system menu canceled on tab or selection change, STA released OK");
        var before = PaneState();
        var rows = Model.Entries;
        var selection = SelectedRows().Select(e => e.Path).ToHashSet();
        var target = Directory.CreateDirectory(Path.Combine(root, "stop-navigation")).FullName;
        File.WriteAllText(Path.Combine(target, "target.txt"), "sample");
        bool stopVisible = false;
        void Stop(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(Model.Status) || !Model.Reading) return;
            stopVisible = Refresh.IsEnabled && RefreshSymbol.Glyph == "\uE711" &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(Refresh) == T("停止读取");
            RefreshOrCancel(Refresh, new RoutedEventArgs());
        }
        Model.PropertyChanged += Stop;
        bool restored;
        try
        {
            restored = await RestorePane(new(target, [], [], true)
                { ShowExtensions = !before.ShowExtensions, GroupColumn = "Date", ViewMode = 2 });
        }
        finally { Model.PropertyChanged -= Stop; }
        if (!stopVisible || restored || Model.Busy || !ReferenceEquals(rows, Model.Entries) ||
            Model.Current != before.Path || viewMode != before.ViewMode || showExtensions != before.ShowExtensions ||
            RefreshSymbol.Glyph != "\uE72C" || !selection.SetEquals(SelectedRows().Select(e => e.Path)))
            throw new Exception("canceled pane restore " + Model.Error);
        var pending = Model.Navigate(target);
        var expected = Path.TrimEndingDirectorySeparator(root);
        var latest = Model.Navigate(root);
        await Task.WhenAll(pending, latest);
        if (Model.Busy || Model.Current != expected || Model.Error.Length > 0 ||
            !Files.IsHitTestVisible || !Refresh.IsEnabled)
            throw new Exception($"superseded navigation {Model.Current} != {expected}, busy={Model.Busy}, " +
                $"list={Files.IsHitTestVisible}, refresh={Refresh.IsEnabled}, error={Model.Error}");
        var hidden = Path.Combine(target, "hidden.txt");
        File.WriteAllText(hidden, "sample");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        await Model.Navigate(target);
        if (!await Model.SetHiddenAsync(false) || Files.Items.Count != 1 || Model.ShowHidden ||
            !await Model.SetHiddenAsync(true) || Files.Items.Count != 2 || !Model.ShowHidden)
            throw new Exception("hidden items after supersession");
        log("stop button, canceled workspace restore, retained selection, latest navigation and hidden items OK");
    }

    async Task ProbeKeyboardMenu(Action<string> log)
    {
        foreach (int mode in new[] { 0, 1, 2 })
        {
            SetView(mode);
            ClearSelection();
            Files.ScrollIntoView(Model.Entries[0], ScrollIntoViewAlignment.Leading);
            await Task.Delay(110);
            if (KeyboardMenuTarget(null) != Files) throw new Exception("background menu target");
            Files.SelectRange(new(0, 2));
            var selection = SelectedRows();
            if (Files.ContainerFromIndex(0) is not ListViewItem first ||
                Files.ContainerFromIndex(1) is not ListViewItem second ||
                KeyboardMenuTarget(second.ContentTemplateRoot) != second || KeyboardMenuTarget(null) != first)
                throw new Exception($"keyboard target in view {mode}");
            var keyboard = OpenKeyboardMenu(second);
            await Task.Delay(140);
            if (!keyboard.IsOpen || !fileMenuOpen || keyboard.Target != second ||
                !selection.SequenceEqual(SelectedRows())) throw new Exception($"keyboard menu in view {mode}");
            keyboard.Hide();
            await Task.Delay(180);
            Files.ScrollIntoView(Model.Entries[^1], ScrollIntoViewAlignment.Leading);
            await Task.Delay(140);
            if (fileMenuOpen || KeyboardMenuTarget(null) != Files || !selection.SequenceEqual(SelectedRows()))
                throw new Exception($"offscreen keyboard menu in view {mode}");
        }
        ClearSelection();
        SetView(0);
        Files.ScrollIntoView(Model.Entries[0], ScrollIntoViewAlignment.Leading);
        await Task.Delay(110);
        log("keyboard menus preserve multi-selection, focus target and viewport in details and icons OK");
    }

    internal async Task ProbeGrouping(string root, Action<string> log)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "grouped-list")).FullName;
        for (int i = 0; i < 140; i++)
            File.WriteAllText(Path.Combine(directory, $"row{i:000}." + (i % 2 == 0 ? "zip" : "txt")), "demo");
        await Model.Navigate(directory);
        SetView(0);
        await Task.Delay(150);
        var menu = CreateMenu();
        if (!menu.Items.OfType<MenuFlyoutSubItem>().Any(item => item.Text == T("分组方式") && item.Items.Count == 4))
            throw new Exception("missing group choices");
        await ProbeKeyboardMenu(log);
        Files.SelectRange(new(0, 2));
        var selected = SelectedRows().Select(e => e.Path).ToHashSet();
        await Model.GroupAsync("Kind");
        void Check(string step, int labels)
        {
            if (Files.Items.Count != 140 || Model.Entries.Count(e => e.HasGroupLabel) != labels ||
                !selected.SetEquals(SelectedRows().Select(e => e.Path)))
                throw new Exception("group selection/labels " + step);
        }
        Check("kind", 2);
        foreach (var mode in new[] { 1, 2, 0, 2, 0 })
        {
            SetView(mode);
            await Task.Delay(80);
            Check($"view {mode}", mode == 0 ? 2 : 0);
        }
        await Model.SortAsync("Name");
        Check("sort", 2);
        Files.ScrollIntoView(Model.Entries[0], ScrollIntoViewAlignment.Leading);
        await Task.Delay(200);
        if (Files.ContainerFromIndex(0) is not ListViewItem { ContentTemplateRoot: Grid grid } ||
            grid.FindName("GroupHeading") is not Button { ActualHeight: > 0 } heading ||
            Row(heading) != null || Files.ItemsPanelRoot.Children.Count >= 140)
            throw new Exception("group header or virtualization");
        ((IInvokeProvider)new ButtonAutomationPeer(heading)).Invoke();
        await Task.Delay(120);
        if (SelectedRows().Length != 70 || SelectedRows().Any(row => row.Kind != Model.Entries[0].Kind))
            throw new Exception("select group");
        Files.SelectAll();
        if (SelectedRows().Length != 140) throw new Exception("select all in groups");
        await Model.GroupAsync(null);
        if (SelectedRows().Length != 140 || Model.Entries.Any(e => e.HasGroupLabel))
            throw new Exception("clear groups");
        ClearSelection();
        log("group menu, heading, selection, sort, repeated view changes and virtualization OK");
    }

    internal async Task ProbeVersions(string root, Action<string> log)
    {
        var store = PlatformStore.Current!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "versions-view")).FullName;
        string path = Path.Combine(folder, "first.txt");
        File.WriteAllText(path, "first");
        File.WriteAllText(path + ":note", "one");
        await Model.Navigate(folder);
        VersionPanel Panel() => (VersionPanel)PropertyHost.Child;
        Button Button(string name) => (Button)Panel().FindName(name);
        void Click(string name) => ((IInvokeProvider)new ButtonAutomationPeer(Button(name))).Invoke();
        ListView List() => (ListView)Panel().FindName("VersionsList");
        CheckBox Protect() => (CheckBox)Panel().FindName("Protect");
        string Feedback() => ((TextBlock)Panel().FindName("Feedback")).Text;
        async Task Wait(Func<bool> condition, string step)
        {
            for (int i = 0; i < 200; i++)
            {
                if (condition()) return;
                await Task.Delay(25);
            }
            var message = PropertyHost.Child is VersionPanel ? Feedback() : Model.Status;
            throw new Exception($"versions {step}: {message} {Model.Error}");
        }

        var entry = Model.Entries.Single();
        Files.SelectedItem = entry;
        if (!CreateMenu().Items.OfType<MenuFlyoutItem>().Any(item => item.Text == T("文件版本…")))
            throw new Exception("versions missing from single-file menu");
        await ShowVersions(entry);
        if (Button("Save").Visibility != Visibility.Visible || Feedback() != T("暂无版本"))
            throw new Exception("versions initial " + Feedback());
        Click("Save");
        await Wait(() => List().Items.Count == 1 && Button("Save").IsEnabled, "save");
        File.WriteAllText(path, "edited");
        List().SelectedIndex = 0;
        await Wait(() => Button("Restore").IsEnabled, "enable restore");
        var before = Width;
        try
        {
            foreach (double w in new[] { 760, 390, 300, 580 })
            {
                Width = w;
                await Task.Delay(80);
                if (PropertyHost.ActualWidth <= 0 || PropertyHost.ActualWidth > Sheet.ActualWidth ||
                    PropertyHost.ActualHeight > Sheet.ActualHeight || Panel().ActualWidth > PropertyHost.ActualWidth ||
                    Button("Restore").ActualWidth <= 0)
                    throw new Exception($"versions panel overflow {w} {PropertyHost.ActualWidth}");
            }
        }
        finally { Width = before; }
        Click("Restore");
        string copy = Path.Combine(folder, "first (2).txt");
        await Wait(() => PropertyHost.Child == null && SelectedRows().SingleOrDefault()?.Path == copy, "result selected");
        if (File.ReadAllText(path) != "edited" || File.ReadAllText(copy) != "first" ||
            File.ReadAllText(copy + ":note") != "one") throw new Exception("version contents");
        ClearSelection();
        if (!CreateMenu().Items.OfType<MenuFlyoutItem>().Any(item => item.Text == T("文件版本…")))
            throw new Exception("versions missing on folder background");
        await ShowVersions(new(folder, true, ""));
        if (Protect().Visibility != Visibility.Visible || Button("Save").Visibility != Visibility.Collapsed ||
            List().Items.Count != 1) throw new Exception("folder versions " + Feedback());
        try
        {
            ((IToggleProvider)new CheckBoxAutomationPeer(Protect())).Toggle();
            await Wait(() => Feedback() == T("已保存") && Protect().IsChecked == true, "toggle");
            if (!store.List<string>("protected").Contains(folder)) throw new Exception("protection not persisted");
            Click("Dismiss");
            await Wait(() => PropertyHost.Child == null, "dismiss");
            await ShowVersions(new(folder, true, ""));
            if (Protect().IsChecked != true) throw new Exception("protection lost");
            var opening = ShowVersions(new(folder, true, ""));
            await Model.Navigate(root);
            await opening;
            if (PropertyHost.Child != null || VersionPanel.HasPendingWrites) throw new Exception("stale versions");
        }
        finally { store.Put<string?>("protected", folder, null); }
        log("file versions, named streams, keep both, resize, protection, navigation and result focus OK");
    }

    internal async Task ProbeProperties(string root, Action<string> log)
    {
        static async Task Wait(Func<bool> condition, string step)
        {
            for (int i = 0; i < 200; i++)
            {
                if (condition()) return;
                await Task.Delay(25);
            }
            throw new Exception("properties " + step);
        }
        PropertyPanel Panel() => (PropertyPanel)PropertyHost.Child;
        Button Button(string name) => (Button)Panel().FindName(name);
        void Click(string name) => ((IInvokeProvider)new ButtonAutomationPeer(Button(name))).Invoke();
        bool Contains(string name, string value) => ((Grid)Panel().FindName(name)).Children
            .OfType<TextBlock>().Any(block => block.Text == value);

        Files.SelectRange(new(0, 2));
        if (!CreateMenu().Items.OfType<MenuFlyoutItem>().Any(i => i.Text == T("属性") &&
            i.KeyboardAcceleratorTextOverride == "Alt+Enter")) throw new Exception("no properties for selection");
        ShowProperties(References());
        await Wait(() => Contains("Sizes", "8 B"), "multi size");
        if (Button("Advanced").Visibility != Visibility.Collapsed) throw new Exception("multi advanced");
        Click("Dismiss");
        await Wait(() => PropertyHost.Child == null, "dismiss");

        ClearSelection();
        ShowProperties(References());
        await Wait(() => Button("Calculate").Visibility == Visibility.Visible, "directory request");
        if (((Grid)Panel().FindName("Sizes")).Children.Count > 0) throw new Exception("eager directory scan");
        Click("Calculate");
        await Wait(() => Contains("Sizes", "560 B"), "directory total");
        var width = Width;
        try
        {
            foreach (var w in new[] { 780, 392, 300, 640 })
            {
                Width = w;
                await Task.Delay(80);
                if (PropertyHost.ActualWidth <= 0 || PropertyHost.ActualWidth > Sheet.ActualWidth ||
                    PropertyHost.ActualHeight > Sheet.ActualHeight || Panel().ActualWidth > PropertyHost.ActualWidth)
                    throw new Exception($"properties {w} overflow {PropertyHost.ActualWidth} / {Sheet.ActualWidth}");
            }
        }
        finally { Width = width; }
        var first = Model.Entries[0];
        ShowProperties(Model.Entries);
        ShowProperties([first]);
        await Wait(() => Contains("Fields", first.Path) && Contains("Fields", "4 B"), "replacement");
        await Task.Delay(120);
        if (Button("Advanced").Visibility != Visibility.Visible || Contains("Sizes", "560 B"))
            throw new Exception("properties stale state");
        await Model.Navigate(root);
        if (PropertyHost.Child != null) throw new Exception("properties survived navigation");
        log("Mika properties, multi selection, on-demand folder scan, resize, replacement and navigation OK");
    }

    internal async Task ProbeCutFeedback()
    {
        // Never call CopySelection, Publish or Clipboard.Clear from the test process.
        var first = Model.Entries[0];
        Files.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
        await Task.Delay(160);
        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot);
        SetCutPaths([first.Path]);
        if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot) != focused)
            throw new Exception("cut stole focus");
        void Check(int index, bool dim)
        {
            if (Files.ContainerFromIndex(index) is not ListViewItem { ContentTemplateRoot: Grid row } ||
                row.FindName("FileSymbol") is not UIElement symbol || Math.Abs(symbol.Opacity - (dim ? .45 : 1)) > .001 ||
                row.FindName("DisplayLabel") is not TextBlock { Opacity: 1 } ||
                viewMode != 0 && (row.FindName("Thumbnail") is not Image image || image.Opacity != symbol.Opacity))
                throw new Exception($"unexpected dimming for row {index} view {viewMode}");
        }
        foreach (int mode in new[] { 0, 1, 2, 0 })
        {
            SetView(mode, false);
            Files.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
            await Task.Delay(140);
            Files.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
            await Task.Delay(100);
            Check(0, true);
            Check(1, false);
            Files.ScrollIntoView(Model.Entries[120], ScrollIntoViewAlignment.Leading);
            await Task.Delay(160);
            Check(120, false);
            Files.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
            await Task.Delay(160);
            Check(0, true);
        }
        SetCutPaths(null);
        Check(0, false);
        using var previous = BeginClipboardRequest(true);
        var pending = PrepareSelection(Model.Entries, true, previous.Token);
        using var newer = BeginClipboardRequest(false);
        try
        {
            await pending;
            throw new Exception("superseded cut produced a package");
        }
        catch (OperationCanceledException) when (previous.IsCancellationRequested) { }
        if (CancelCut() || newer.IsCancellationRequested) throw new Exception("Esc canceled copy");
        using var last = BeginClipboardRequest(true);
        if (!CancelCut() || !last.IsCancellationRequested || !newer.IsCancellationRequested)
            throw new Exception("Esc did not cancel pending cut");
        preparingClipboard = null;
    }

    internal async Task ProbeBatchDialog()
    {
        var rows = SelectedRows();
        if (rows.Length != 3) throw new Exception("rename dialog missing selection");
        await RenameMany(rows);
        if (SelectedRows().Length != 3 || !rows.All(row => File.Exists(Path.Combine(row.Location, "done-" + row.Name))))
            throw new Exception("batch rename dialog did not commit " + Model.Error);
    }

    internal async Task ProbeBatchRename(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "rename-stop")).FullName;
        foreach (var name in new[] { "a", "b", "c" }) File.WriteAllText(Path.Combine(folder, name), name);
        await Model.Navigate(folder);
        Files.SelectAll();
        var selected = SelectedRows();
        var plan = BatchRename.Plan(selected, "{n}", "", "");
        var undo = PendingEdit(false);
        var list = Model.Entries;
        bool sawStop = false;
        void CancelRename(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(Model.Status) || renaming == null ||
                Model.Status != F("正在重命名 {0} / {1} 项", 0, 3)) return;
            sawStop = Refresh.IsEnabled && RefreshSymbol.Glyph == "\uE711" &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(Refresh) == T("停止重命名");
            RefreshOrCancel(Refresh, new RoutedEventArgs());
        }
        Model.PropertyChanged += CancelRename;
        try { await ApplyRenamePlan(plan); }
        finally { Model.PropertyChanged -= CancelRename; }
        if (!sawStop || renaming != null || RefreshSymbol.Glyph != "\uE72C" || PendingEdit(false) != undo ||
            !ReferenceEquals(list, Model.Entries) || !selected.SequenceEqual(SelectedRows()) ||
            !plan.All(step => File.Exists(step.Source.Path)) || Model.Status != T("已取消"))
            throw new Exception($"rename stop: {sawStop} {Model.Status} {Model.Error}");
        var late = plan[1].Target;
        File.WriteAllText(late, "late");
        await ApplyRenamePlan(plan);
        if (Model.Error.Length == 0 || File.ReadAllText(late) != "late" ||
            PendingEdit(false)?.Edit.Count != 1 || SelectedRows().Single().Path != plan[0].Target)
            throw new Exception("rename conflict did not retain completed item " + Model.Error);
        await ReplayEdit(false);
        if (!plan.All(step => File.Exists(step.Source.Path)) || File.ReadAllText(late) != "late")
            throw new Exception("partial rename undo touched conflict " + Model.Error);
        var clean = BatchRename.Plan(selected, "new-{name}", "", "");
        await ApplyRenamePlan(clean);
        void Verify(bool forward)
        {
            var expected = clean.Select(step => forward ? step.Target : step.Source.Path).ToHashSet(StringComparer.Ordinal);
            if (!expected.All(File.Exists) || !expected.SetEquals(SelectedRows().Select(row => row.Path)) ||
                File.ReadAllText(late) != "late")
                throw new Exception("rename files or selection not restored " + Model.Error);
        }
        Verify(true);
        await ReplayEdit(false);
        Verify(false);
        await ReplayEdit(true);
        Verify(true);
    }

    internal async Task ProbeArchive(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "archive")).FullName;
        var file = Path.Combine(folder, "sample.bin");
        var data = new byte[4 * 1024 * 1024];
        new Random(10).NextBytes(data);
        await File.WriteAllBytesAsync(file, data);
        await Model.Navigate(folder);
        string path = Path.Combine(folder, "package.zip");
        bool sawCheck = false, sawCancel = false;
        void Observe(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(Model.Status) || archiveRequest == null ||
                CancelZip.Visibility != Visibility.Visible || !CancelZip.IsEnabled) return;
            if (Model.Status.StartsWith(T("正在校验"))) sawCheck = true;
            if (!sawCancel && Model.Status.StartsWith(T("压缩为 ZIP")) && Model.Status.Contains(" KB"))
            {
                sawCancel = true;
                CancelArchive(CancelZip, new RoutedEventArgs());
            }
        }

        async Task Run(bool extract)
        {
            var selected = Model.Entries.Single(e => e.Path == (extract ? path : file));
            Files.SelectedItem = selected;
            var operation = CreateOutput(extract ? T("解压到新文件夹") : T("压缩为 ZIP"),
                extract ? "result" : "package.zip",
                (name, token, progress) => extract ? ExplorerFiles.ExtractAsync(path, name, token, progress) :
                    ExplorerFiles.CompressAsync(folder, name, [selected], token, progress), folder, true);
            if (inlineMode != InlineMode.Create) throw new Exception("missing ZIP name input");
            await CommitInline();
            await operation;
            await Task.Delay(80);
            if (CancelZip.Visibility != Visibility.Collapsed || archiveRequest != null || InUse ||
                Model.Error.Length != 0 || Model.Status.StartsWith(T("正在校验")))
                throw new Exception($"archive completion: {Model.Status} {Model.Error}");
        }

        Model.PropertyChanged += Observe;
        try
        {
            await Run(false);
            if (!sawCancel || File.Exists(path) || Directory.GetFileSystemEntries(folder).Length != 1 ||
                SelectedRows().SingleOrDefault()?.Path != file || Model.Status != T("已取消"))
                throw new Exception($"ZIP cancel: {sawCancel} {Model.Status}");
            await Run(false);
            if (!sawCheck || SelectedRows().SingleOrDefault()?.Path != path)
                throw new Exception("ZIP selection or verification: " + Model.Status);
            sawCheck = false;
            await Run(true);
            string output = Path.Combine(folder, "result");
            if (!sawCheck || SelectedRows().SingleOrDefault()?.Path != output ||
                !data.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(output, "sample.bin"))))
                throw new Exception("extract selection or verification: " + Model.Status);
        }
        finally { Model.PropertyChanged -= Observe; }
    }

    internal async Task ProbeInlineRename(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "inline-rename")).FullName;
        var path = Path.Combine(folder, "a.b.txt");
        var occupied = Path.Combine(folder, "taken.txt");
        var target = Path.Combine(folder, "{n}.txt");
        File.WriteAllText(path, "first");
        File.WriteAllText(occupied, "occupied");
        await Model.Navigate(folder);
        async Task Start()
        {
            var row = Model.Entries.Single(item => item.Path == path);
            Files.SelectedItem = row;
            Files.ScrollIntoView(row);
            await Task.Delay(80);
            BeginRename(row);
            await Task.Delay(50);
            if (inlineMode != InlineMode.Rename || inlineCapture == null ||
                (await inlineCapture).Selection == null || InlineEditor.SelectionStart != 0 ||
                InlineEditor.SelectionLength != 3)
                throw new Exception($"inline selection: mode={inlineMode} busy={Model.Busy} capture={inlineCapture?.Status} " +
                    $"start={InlineEditor.SelectionStart} length={InlineEditor.SelectionLength} text={InlineEditor.Text}");
        }
        var previous = PendingEdit(false);
        await Start();
        foreach (var invalid in new[] { "NUL.tar.gz", "COM¹", "taken.txt" })
        {
            InlineEditor.Text = invalid;
            await CommitInline();
            if (inlineMode != InlineMode.Rename || InlineError.Visibility != Visibility.Visible ||
                !InlineEditor.IsEnabled || inlineBusy || PendingEdit(false) != previous)
                throw new Exception("inline invalid name " + invalid);
        }
        File.Move(path, path + ".old");
        File.WriteAllText(path, "second");
        InlineEditor.Text = "{n}.txt";
        await CommitInline();
        if (File.Exists(target) || File.ReadAllText(path) != "second" || PendingEdit(false) != previous ||
            inlineMode != InlineMode.Rename || InlineError.Visibility != Visibility.Visible)
            throw new Exception("inline changed source was renamed");
        CancelInline();
        // The fixture replaced this row. Start the next independent edit from the new listing.
        await RefreshListing();
        await Start();
        InlineEditor.Text = "taken.txt";
        await CommitInline(cancelOnInvalid: true);
        if (inlineMode != InlineMode.None || File.ReadAllText(occupied) != "occupied")
            throw new Exception("inline blur after a conflict");
        await Start();
        InlineEditor.Text = "{n}.txt";
        await CommitInline(cancelOnInvalid: true);
        if (inlineMode != InlineMode.None || File.ReadAllText(target) != "second" ||
            SelectedRows().Single().Path != target || File.ReadAllText(path + ".old") != "first")
            throw new Exception("literal rename failed " + Model.Error);
        await ReplayEdit(false);
        if (File.ReadAllText(path) != "second" || File.Exists(target))
            throw new Exception("inline undo failed " + Model.Error);
        await ReplayEdit(true);
        if (File.ReadAllText(target) != "second" || File.Exists(path))
            throw new Exception("inline redo failed " + Model.Error);
    }

    sealed class ImmediateProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    internal async Task ProbePartialCopyUndo(string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "partial-copy-undo")).FullName;
        string[] sources = [Path.Combine(dir, "part-a"), Path.Combine(dir, "part-b")];
        foreach (string source in sources) File.WriteAllText(source, "sample");
        await Model.Navigate(dir);
        if (!await Schedule(sources, dir, false) || PendingEdit(false) is not { Edit.IsCopy: true } item)
            throw new Exception("partial copy setup " + Model.Error);
        var targets = item.Edit.CopyTargets;
        var ids = targets.ToDictionary(path => path, TransferJob.Identity);
        string? changed = null;
        try
        {
            try
            {
                await item.Edit.UndoCopyAsync(ownerHandle, new ImmediateProgress(count =>
                {
                    if (count != 1) return;
                    changed = targets.Single(File.Exists);
                    File.Move(changed, changed + ".old");
                    File.WriteAllText(changed, "other");
                }));
                throw new Exception("expected partial copy undo failure");
            }
            catch (PartialCopyUndoException error) when (PendingEdit(false) == item)
            {
                SplitCopyUndo(item, error);
            }
            string removed = PendingEdit(true)!.Edit.CopyTargets.Single();
            if (changed == null || changed == removed || PendingEdit(false)!.Edit.CopyTargets.Single() != changed)
                throw new Exception("partial copy history did not split");
            await ReplayEdit(true);
            if (File.ReadAllText(changed) != "other" || TransferJob.Identity(removed) != ids[removed] ||
                TransferJob.Identity(changed + ".old") != ids[changed])
                throw new Exception("partial copy redo picked the wrong file " + Model.Error);
            await ReplayEdit(false);
            await ReplayEdit(false);
            if (File.ReadAllText(changed) != "other" || Model.Error.Length == 0 || File.Exists(removed))
                throw new Exception("partial copy retry removed the replacement");
            await ReplayEdit(true);
            if (TransferJob.Identity(removed) != ids[removed]) throw new Exception("partial copy redo lost original ID");
        }
        finally
        {
            var left = (await ShellFiles.ReadBinAsync()).Where(row => targets.Contains(row.OriginalPath)).ToArray();
            if (left.Length > 0) await ShellFiles.RestoreAsync(left, dir);
        }
    }

    internal async Task ProbeDeletionLogFailure(string root)
    {
        var store = PlatformStore.Current!;
        if (!Versions.Inside(AppContext.BaseDirectory, store.Root))
            throw new Exception("test database must be inside the disposable host");
        var folder = Directory.CreateDirectory(Path.Combine(root, "log-recovery")).FullName;
        var source = Path.Combine(folder, "report.txt");
        var copy = Path.Combine(folder, "report (2).txt");
        File.WriteAllText(source, "recover");
        await Model.Navigate(folder);
        if (!await Schedule([source], folder, false)) throw new Exception("log failure setup " + Model.Error);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(store.Root, "platform.db"), Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_delete_history BEFORE INSERT ON records
            WHEN new.kind='history' AND json_extract(new.data,'$.Action')='Delete'
            BEGIN SELECT RAISE(ABORT, 'probe-rejection'); END
            """;
        command.ExecuteNonQuery();
        try
        {
            var id = TransferJob.Identity(copy);
            await ReplayEdit(false);
            if (File.Exists(copy) || PendingEdit(true)?.Edit.IsCopy != true || !Model.Error.Contains("probe-rejection"))
                throw new Exception("copy undo after log failure " + Model.Error);
            await ReplayEdit(true);
            if (TransferJob.Identity(copy) != id || PendingEdit(false)?.Edit.IsCopy != true)
                throw new Exception("copy redo after log failure " + Model.Error);
            Files.SelectedItem = Model.Entries.Single(row => row.Path == source);
            await InvokeAsync(ActionId.Delete);
            if (File.Exists(source) || PendingEdit(false)?.Edit.IsDeletion != true || !Model.Error.Contains("probe-rejection"))
                throw new Exception("recycle after log failure " + Model.Error);
            await ReplayEdit(false);
            if (File.ReadAllText(source) != "recover" || PendingEdit(false)?.Edit.IsCopy != true)
                throw new Exception("recycle undo after log failure " + Model.Error);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER reject_delete_history";
            command.ExecuteNonQuery();
            var remaining = (await ShellFiles.ReadBinAsync()).Where(e => e.OriginalPath == source || e.OriginalPath == copy).ToArray();
            if (remaining.Length > 0) await ShellFiles.RestoreAsync(remaining, folder);
        }
    }

    internal async Task ProbeCopyUndo(string root)
    {
        var target = Directory.CreateDirectory(Path.Combine(root, "copy-undo")).FullName;
        var path = Path.Combine(target, "copy.txt");
        var copy = Path.Combine(target, "copy (2).txt");
        File.WriteAllText(path, "source");
        await Model.Navigate(target);
        if (!await Schedule([path], target, false) || PendingEdit(false)?.Edit.IsCopy != true)
            throw new Exception("copy missing from undo history");
        var id = TransferJob.Identity(copy);
        var undo = PendingEdit(false);
        Files.SelectedIndex = 0;
        var selected = SelectedRows();
        var rows = Model.Entries;
        bool sawStop = false;
        void CancelCheck(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(Model.Status) || copyCheck == null ||
                Model.Status != F("正在核对副本 · {0}%", 0)) return;
            sawStop = Refresh.IsEnabled && RefreshSymbol.Glyph == "\uE711" &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(Refresh) == T("停止核对");
            RefreshOrCancel(Refresh, new RoutedEventArgs());
        }
        Model.PropertyChanged += CancelCheck;
        try { await ReplayEdit(false); }
        finally { Model.PropertyChanged -= CancelCheck; }
        if (!sawStop || copyCheck != null || RefreshSymbol.Glyph != "\uE72C" || Model.Error.Length > 0 ||
            !ReferenceEquals(rows, Model.Entries) || !selected.SequenceEqual(SelectedRows()) ||
            TransferJob.Identity(copy) != id || PendingEdit(false) != undo || Model.Status != T("已取消"))
            throw new Exception($"copy check cancellation: stop={sawStop} status={Model.Status} error={Model.Error}");
        for (int i = 0; i < 2; i++)
        {
            await ReplayEdit(false);
            if (File.Exists(copy) || !File.Exists(path) || PendingEdit(true)?.Edit.IsCopy != true)
                throw new Exception("copy undo failed " + Model.Error);
            await ReplayEdit(true);
            if (TransferJob.Identity(copy) != id || File.ReadAllText(copy) != "source" ||
                PendingEdit(false)?.Edit.IsCopy != true) throw new Exception("copy redo failed " + Model.Error);
        }
        File.WriteAllText(copy, "edited");
        await ReplayEdit(false);
        if (File.ReadAllText(copy) != "edited" || Model.Error.Length == 0)
            throw new Exception("copy undo did not preserve a modified file");
        var folder = Directory.CreateDirectory(Path.Combine(root, "unstamped")).FullName;
        if (!await Schedule([folder], target, false) || PendingEdit(false) != null)
            throw new Exception("untracked copy exposed an unrelated undo");
    }

    internal async Task ProbeCutReplacement(string root)
    {
        var file = Path.Combine(root, "cut.txt");
        var dest = Directory.CreateDirectory(Path.Combine(root, "paste")).FullName;
        File.WriteAllText(file, "original");
        var selection = await PrepareSelection([new(file, false, "")], true);
        using var package = selection.Package;
        File.Move(file, file + ".old");
        File.WriteAllText(file, "replacement");
        if (await PasteSelection(selection, dest) || File.ReadAllText(file) != "replacement" ||
            File.ReadAllText(file + ".old") != "original" || Directory.EnumerateFileSystemEntries(dest).Any())
            throw new IOException("Cut moved a replacement");
        var job = Jobs.Single(j => j.Spec.Source == file);
        if (job.State != "失败" || job.CanRetry) throw new IOException("cut replacement not protected");
        RemoveJob(job);
    }

    internal Task<bool> ProbeMove(string path, string target) => Schedule([path], target, true);

    internal async Task ProbeDestination(string source, string target)
    {
        await Model.Navigate(Path.GetDirectoryName(source)!);
        var entry = Model.Entries.Single(row => row.Path == source);
        TransferToFolder([entry], true);
        await Task.Delay(150);
        if (DestinationBar.ActualHeight <= 0 || ApplyDestination.IsEnabled || DestinationBar.ActualWidth > Root.ActualWidth)
            throw new Exception("invalid same-folder move or layout");
        await Model.Navigate(target);
        if (!ApplyDestination.IsEnabled || destinationSources.Single().Path != source) throw new Exception("lost source");
        CancelDestination(this, new RoutedEventArgs());
        if (!File.Exists(source) || Directory.GetFiles(target).Length > 0) throw new Exception("cancel wrote data");
        await Model.Navigate(Path.GetDirectoryName(source)!);
        TransferToFolder([entry], false);
        await Model.Navigate(target);
        UseCurrentFolder(this, new RoutedEventArgs());
    }

    internal async Task ProbeDrag(string path, string target)
    {
        var data = new DataPackage();
        data.SetData(InternalDragFormat, true);
        activeDrag = [new Entry(path, false, "")];
        sourceRoot = DropTarget.CommonRoot(activeDrag);
        try
        {
            if (!await DropFiles(data.GetView(), target, DataPackageOperation.Link) ||
                !await DropFiles(data.GetView(), target, DataPackageOperation.Copy))
                throw new IOException("internal drag rejected");
        }
        finally { activeDrag = null; sourceRoot = null; }
    }

    internal async Task ProbeDeleteGuard(string root, Func<Task, int, Action, Task> approve)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "delete-review")).FullName;
        string tree = Directory.CreateDirectory(Path.Combine(work, "tree")).FullName;
        var child = Path.Combine(tree, "nested.txt");
        File.WriteAllText(child, "keep");
        await Model.Navigate(work);
        Files.SelectedItem = Model.Entries.Single(row => row.Path == tree);
        var previous = PendingEdit(false);
        var original = Model.Entries;
        bool sawStop = false;
        void Stop(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(Model.Status) || preparingDeletion == null ||
                Model.Status != F("正在核对待删除项目 · {0:N0} 项", 0)) return;
            sawStop = Refresh.IsEnabled && RefreshSymbol.Glyph == "\uE711" &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(Refresh) == T("停止核对");
            RefreshOrCancel(Refresh, new RoutedEventArgs());
        }
        Model.PropertyChanged += Stop;
        try { await InvokeAsync(ActionId.Delete, true); }
        finally { Model.PropertyChanged -= Stop; }
        if (!sawStop || preparingDeletion != null || RefreshSymbol.Glyph != "\uE72C" ||
            original != Model.Entries || SelectedRows().Single().Path != tree || Model.Status != T("已取消") ||
            !File.Exists(child) || PendingEdit(false) != previous || deletingPaths.Contains(tree))
            throw new Exception("delete check cancellation failed " + Model.Error);
        var removeFolder = InvokeAsync(ActionId.Delete, true);
        await approve(removeFolder, 2, () => File.WriteAllText(Path.Combine(tree, "late.txt"), "late"));
        await removeFolder;
        if (!File.Exists(child) || !File.Exists(Path.Combine(tree, "late.txt")) || Model.Error.Length == 0)
            throw new Exception("delete approved unexpected child");
        var settings = preferences;
        try
        {
            preferences = settings with { ConfirmRecycle = true };
            foreach (bool permanent in new[] { false, true })
            {
                var file = Path.Combine(work, permanent ? "permanent.txt" : "recycle.txt");
                File.WriteAllText(file, "first");
                await RefreshListing();
                Files.SelectedItem = Model.Entries.Single(row => row.Path == file);
                var task = InvokeAsync(ActionId.Delete, permanent);
                await approve(task, 1, () =>
                {
                    var stamp = File.GetLastWriteTimeUtc(file);
                    File.Move(file, file + ".original");
                    File.WriteAllText(file, "other");
                    File.SetLastWriteTimeUtc(file, stamp);
                });
                await task;
                if (Model.Error.Length == 0 || PendingEdit(false) != previous ||
                    File.ReadAllText(file) != "other" || File.ReadAllText(file + ".original") != "first")
                    throw new Exception("delete approved a replacement");
            }
        }
        finally { preferences = settings; }
    }

    internal async Task ProbeProtectedCancel(string root)
    {
        var store = PlatformStore.Current!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "protected-stop")).FullName;
        var path = Path.Combine(folder, "large.dat");
        using (var output = File.Create(path)) output.SetLength(32 * 1024 * 1024);
        store.Put("protected", folder, folder);
        await Model.Navigate(folder);
        var row = Model.Entries.Single(entry => entry.Path == path);
        Files.SelectedItem = row;
        var previous = PendingEdit(false);
        bool stopped = false;
        void StopSaving(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(Model.Status) || preparingDeletion == null ||
                Model.Status != F("正在保存版本 · {0:N0} / {1:N0}", 0, 1)) return;
            stopped = RefreshSymbol.Glyph == "\uE711" && StopEdit();
        }
        var prior = preferences;
        Model.PropertyChanged += StopSaving;
        try
        {
            preferences = prior with { ConfirmRecycle = false };
            await DeleteSelection([row], false);
            await Task.Delay(60);
            if (!stopped || preparingDeletion != null || !File.Exists(path) || Model.Error.Length != 0 ||
                Model.Status != T("已取消") || SelectedRows().SingleOrDefault()?.Path != path ||
                PendingEdit(false) != previous || RefreshSymbol.Glyph != "\uE72C")
                throw new Exception($"protected cancel: {stopped} {Model.Status} {Model.Error}");
        }
        finally
        {
            preferences = prior;
            Model.PropertyChanged -= StopSaving;
            store.Put<string?>("protected", folder, null);
            if (!File.Exists(path))
            {
                var rows = (await ShellFiles.ReadBinAsync()).Where(e => e.OriginalPath == path).ToArray();
                if (rows.Length > 0) await ShellFiles.RestoreAsync(rows, null);
            }
        }
    }

    internal async Task ProbeDeletion(string path)
    {
        await Model.Navigate(Path.GetDirectoryName(path)!);
        Files.SelectedItem = Model.Entries.Single(item => item.Path == path);
        await InvokeAsync(ActionId.Delete);
        if (Model.Error.Length > 0) throw new IOException(Model.Error);
    }
}
