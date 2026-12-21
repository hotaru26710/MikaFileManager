using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;
using System.Collections.ObjectModel;

namespace Mika;

public sealed partial class BrowserPane
{
    internal static event Action<TransferSpec>? FilesChanged;
    internal static event Action<TransferJob>? TransferAttention;
    internal static event Action? QueueResumed;
    static readonly ObservableCollection<TransferJob> jobs = [];
    internal static ObservableCollection<TransferJob> Jobs => jobs;
    sealed class TransferBatch(TransferJob[] items)
    {
        public readonly TransferJob[] Items = items;
        public readonly TaskCompletionSource<bool[]> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Remaining = items.Length;
        public int AskCount = items.Count(job => job.Spec.Conflict == Conflict.Ask);
        public Conflict? Choice;
        public bool Dismissed;
    }

    static readonly Dictionary<TransferJob, TransferBatch> waiting = [];
    static readonly Queue<TransferJob> ready = [];
    static int activeJobs, queuedJobs, concurrency = 2;
    internal static int PendingJobCount => jobs.Count - activeJobs - queuedJobs;
    static TransferJournal? journal;
    static bool savePending;
    static long journalVersion, savedVersion, savingVersion;
    static Task? currentSave;
    static int preparingTransfers;
    static Lazy<PlatformStore.TransferHistory?>? queueHistory;
    internal static bool NeedsJobSave => savedVersion != journalVersion;
    internal static bool HasFileWork => activeJobs + queuedJobs + preparingTransfers != 0 ||
        publishing is { IsCompleted: false } || deletingPaths.Count > 0 || Browser.HasPendingEdits || VersionPanel.HasPendingWrites || PlatformJob.All.Length > 0;

    internal void RestoreJobs()
    {
        if (journal != null) return;
        journal = new(Path.Combine(DataFolder, "transfers.json"));
        try
        {
            foreach (var job in journal.Load()) jobs.Add(job);
        }
        catch (Exception ex) { Model.Error = T("传输记录读取失败：") + ex.Message; }
    }

    async void SaveJobs(bool immediately = false)
    {
        if (journal == null) return;
        journalVersion++;
        if (!immediately)
        {
            if (savePending) return;
            savePending = true;
            await Task.Delay(350);
            if (!savePending) return;
        }
        try { await FlushJobsAsync(); }
        catch (Exception ex) { Model.Error = T("传输记录保存失败：") + ex.Message; }
    }

    internal static async Task FlushJobsAsync()
    {
        if (journal == null || !NeedsJobSave) return;
        savePending = false;
        long version = journalVersion;
        if (savingVersion != version || currentSave == null || currentSave.IsCompleted)
        {
            savingVersion = version;
            currentSave = journal.SaveAsync(jobs);
        }
        await currentSave;
        if (version == journalVersion) savedVersion = version;
    }

    internal async Task<bool[]> QueueJobs(TransferJob[] batch)
    {
        RestoreJobs();
        if (batch.Length > 1 || batch.Any(j => j.Spec.SourceId == null || j.Spec.DestinationId == null))
        {
            preparingTransfers++;
            try { await Task.Run(() => TransferJob.PrepareBatch(batch)); }
            finally { preparingTransfers--; }
        }
        if (batch.Length == 0) return [];
        var group = new TransferBatch(batch);
        foreach (var job in batch)
        {
            waiting.Add(job, group);
            ready.Enqueue(job);
            queuedJobs++;
            jobs.Add(job);
        }
        SaveJobs(immediately: true);
        Pump();
        return await group.Completion.Task;
    }

    internal static bool CanApplyToBatch(TransferJob job) =>
        waiting.TryGetValue(job, out var group) && group.AskCount > 1 && group.Choice == null;

    internal static bool PromptAllowed(TransferJob job) =>
        !waiting.TryGetValue(job, out var group) || !group.Dismissed;

    internal static void DismissBatch(TransferJob job)
    {
        if (job.State == "等待选择" && waiting.TryGetValue(job, out var group)) group.Dismissed = true;
    }

    void FinishJob(TransferJob job)
    {
        if (job.State != "失败") jobs.Remove(job);
        if (!waiting.Remove(job, out var group)) return;
        if (job.Spec.Conflict == Conflict.Ask) group.AskCount--;
        if (--group.Remaining == 0)
            group.Completion.SetResult(group.Items.Select(item => item.State == "完成").ToArray());
    }

    void ApplyChoice(TransferJob job, TransferBatch group, Conflict choice)
    {
        bool blocked = job.State == "等待选择";
        if (blocked && choice == Conflict.Skip)
        {
            job.Skipped++;
            job.State = "含跳过";
            FinishJob(job);
            return;
        }
        job.ResolveConflict(choice);
        group.AskCount--;
        if (blocked)
        {
            ready.Enqueue(job);
            queuedJobs++;
        }
    }

    internal void DecideConflict(TransferJob job, Conflict choice, bool batch = false)
    {
        if (job.State != "等待选择" || !waiting.TryGetValue(job, out var group)) return;
        if (choice is not (Conflict.KeepBoth or Conflict.Skip)) throw new ArgumentOutOfRangeException(nameof(choice));
        group.Dismissed = false;
        if (batch)
        {
            group.Choice = choice;
            // Running jobs own their specs until they yield. Queued jobs still check
            // for an actual collision, so "skip" never drops an unrelated item.
            foreach (var item in group.Items)
                if (item.Spec.Conflict == Conflict.Ask && item.State is "排队" or "等待选择")
                    ApplyChoice(item, group, choice);
        }
        else ApplyChoice(job, group, choice);
        SaveJobs(jobs.Count == 0);
        Pump();
        QueueResumed?.Invoke();
    }

    internal void SetConcurrency(int value)
    {
        concurrency = Math.Clamp(value, 1, 4);
        Pump();
    }

    void Pump()
    {
        while (activeJobs < concurrency && ready.TryDequeue(out var next))
        {
            if (next.State != "排队") continue;
            queuedJobs--;
            activeJobs++;
            next.State = "运行";
            ExecuteJob(next);
        }
    }

    async void ExecuteJob(TransferJob job)
    {
        job.Time.Start();
        try
        {
            var history = queueHistory ??= new(() => PlatformStore.Current is { } store ? new(store) : null);
            await Task.Run(() => job.Run(history.Value));
            job.State = job.Errors.Count == 0 ? (job.Skipped == 0 ? "完成" : "含跳过") : "失败";
        }
        catch (TransferConflictException) { job.State = "等待选择"; }
        catch (OperationCanceledException) { job.State = "已取消"; }
        catch (Exception ex) { job.Fail(ex); }
        finally
        {
            job.Time.Stop();
            activeJobs--;
            if (job.State != "等待选择") FinishJob(job);
            else if (waiting.TryGetValue(job, out var group) && group.Choice is { } choice)
                ApplyChoice(job, group, choice);
            SaveJobs(jobs.Count == 0);
            Pump();
            if (activeJobs == 0 && queueHistory != null)
            {
                var history = queueHistory;
                queueHistory = null;
                if (history.IsValueCreated && history.Value != null) CloseHistory(history.Value);
            }
            if (job.Done > 0 || job.ResultPath != null) FilesChanged?.Invoke(job.Spec);
            QueueResumed?.Invoke();
            if (job.State == "失败" || job.State == "等待选择" && PromptAllowed(job))
                TransferAttention?.Invoke(job);
            if (job.State == "完成" && MikaApplication.Scheduler.HasTransferEvents)
                try { await Task.Run(() => MikaApplication.Scheduler.TransferComplete(job.Spec)); }
                catch (Exception error) { Model.Error = T("自动化事件失败") + " " + error.Message; }
        }
    }

    async void CloseHistory(PlatformStore.TransferHistory history)
    {
        preparingTransfers++;
        try { await Task.Run(history.Dispose); }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally { preparingTransfers--; }
    }

    internal void RemoveJob(TransferJob job)
    {
        if (job.State == "运行")
        {
            job.Cancellation.Cancel();
            return;
        }
        if (job.State == "排队" && waiting.ContainsKey(job)) queuedJobs--;
        if (job.State is "排队" or "等待选择") job.State = "已取消";
        if (waiting.ContainsKey(job)) FinishJob(job);
        else jobs.Remove(job);
        SaveJobs(jobs.Count == 0);
    }

    internal Func<BrowserPane?>? OtherPane { get; set; }

    Entry[] destinationSources = [];
    bool destinationMove;
    string? checkedDirectory;
    bool allowedDestination;

    void TransferToFolder(Entry[] entries, bool move)
    {
        if (InUse || entries.Length == 0) return;
        destinationSources = entries;
        destinationMove = move;
        checkedDirectory = null;
        PendingSource.Text = entries.Length == 1 ? entries[0].Name : F("{0} 项", entries.Length);
        ToolTipService.SetToolTip(PendingSource, string.Join("\n", entries.Take(5).Select(e => e.Path)));
        ApplyDestination.Content = T(move ? "移动到此处" : "复制到此处");
        DestinationBar.Visibility = Visibility.Visible;
        Motion.Reflow(DestinationBar, 0, -5);
        UpdateDestination();
    }

    void UpdateDestination()
    {
        if (destinationSources.Length == 0) return;
        if (checkedDirectory != Model.Current)
        {
            checkedDirectory = Model.Current;
            allowedDestination = DropTarget.CanTransferTo(destinationSources, checkedDirectory, destinationMove);
            ToolTipService.SetToolTip(ApplyDestination, checkedDirectory);
        }
        ApplyDestination.IsEnabled = Model.Idle && !Model.Searching && allowedDestination;
    }

    void CancelDestination(object sender, RoutedEventArgs args)
    {
        destinationSources = [];
        checkedDirectory = null;
        DestinationBar.Visibility = Visibility.Collapsed;
        PendingSource.Text = "";
        ToolTipService.SetToolTip(PendingSource, null);
        FocusList();
    }

    async void UseCurrentFolder(object sender, RoutedEventArgs args)
    {
        if (InUse || destinationSources.Length == 0 || !ApplyDestination.IsEnabled || Model.Current != checkedDirectory) return;
        var paths = destinationSources.Select(e => e.Path).ToArray();
        var target = Model.Current;
        bool move = destinationMove;
        CancelDestination(sender, args);
        await Schedule(paths, target, move);
    }

    async Task CopyAcross(BrowserPane other)
    {
        if (InUse || listingRows.SelectionCount == 0) return;
        var entries = SelectedRows();
        string target = other.Model.Current;
        if (other.Model.InBin || other.Model.InComputer || other.Model.Searching || other.Model.Busy ||
            !await Task.Run(() => Directory.Exists(target)))
        {
            TransferToFolder(entries, false);
            return;
        }
        await Schedule(entries.Select(e => e.Path).ToArray(), target, false);
    }

    async Task<bool> Schedule(string[] paths, string target, bool move, string[]? sourceIds = null)
    {
        if (paths.Length == 0) return false;
        var policy = preferences.NameConflict;
        var origin = Model.Current;
        try
        {
            PathEdit? edit = null;
            if (move)
            {
                preparingTransfers++;
                try { edit = await Task.Run(() => PathEdit.CaptureMoves(paths, target)); }
                finally { preparingTransfers--; }
            }
            var batch = paths.Select((path, i) => new TransferJob(new(path, target, move, policy, true, 0)
                { SourceId = sourceIds?[i] })).ToArray();
            var completion = QueueJobs(batch);
            Model.Status = F("已加入 {0} 个任务 · Ctrl+J 查看", batch.Length);
            bool success = (await completion).All(ok => ok);
            if (move && batch.Any(j => j.State == "完成"))
            {
                var applied = edit == null ? null : await Task.Run(() => edit.CompletedMoves(batch));
                Record(T("移动"), applied);
                if (applied != null && IsLoaded) OfferUndo(applied, F("已移动 {0} 项", applied.Count));
            }
            else if (!move && batch.Any(j => j.ResultPath != null || j.Done > 0))
            {
                Record(T("复制"), PathEdit.CompletedCopies(batch));
            }
            if (Model.Current == origin && IsLoaded)
            {
                if (batch.Any(j => j.State == "失败")) Model.Status = T("部分任务未完成，请按 Ctrl+J 查看");
                else if (batch.Any(j => j.State == "已取消")) Model.Status = T("已取消");
                else if (!success) Model.Status = F("跳过 {0}", batch.Sum(j => j.Skipped));
                else Model.Status = F(move ? "已移动 {0} 项" : "已复制 {0} 项", batch.Length);
            }
            return success;
        }
        catch (Exception ex) { Model.Error = ex.Message; return false; }
    }
}
