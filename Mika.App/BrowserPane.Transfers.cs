using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace Mika;

public sealed partial class BrowserPane
{
    internal static event Action<TransferSpec>? FilesChanged;
    static readonly ObservableCollection<TransferJob> jobs = [];
    internal static ObservableCollection<TransferJob> Jobs => jobs;
    static readonly Dictionary<TransferJob, TaskCompletionSource<bool>> waiting = [];
    static int activeJobs, concurrency = 2;
    static bool restored;
    static string JobsPath => Path.Combine(DataFolder, "transfers.json");
    record SavedJob(TransferSpec Spec, string State, string[] Errors, TransferSpec[]? FailedFiles, long Bytes = 0, long Total = 0);

    internal void RestoreJobs()
    {
        if (restored) return;
        restored = true;
        if (!File.Exists(JobsPath)) return;
        try
        {
            foreach (var saved in JsonSerializer.Deserialize<SavedJob[]>(File.ReadAllText(JobsPath)) ?? [])
            {
                if (saved.State is "完成" or "含跳过" or "已取消") continue;
                var job = new TransferJob(saved.Spec) { Bytes = saved.Bytes, Total = saved.Total, State = saved.State is "排队" or "运行" ? "待确认恢复" : saved.State };
                job.Errors.AddRange(saved.Errors);
                job.FailedFiles.AddRange(saved.FailedFiles ?? []);
                jobs.Add(job);
            }
        }
        catch (Exception ex) { Model.Error = T("传输记录读取失败：") + ex.Message; }
    }

    void SaveJobs()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            var temp = JobsPath + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, JsonSerializer.Serialize(jobs.Select(j =>
                new SavedJob(j.Spec, j.State, j.State == "运行" ? [] : j.Errors.ToArray(), j.State == "运行" ? [] : j.FailedFiles.ToArray(), j.Bytes, j.Total))));
            File.Move(temp, JobsPath, true);
        }
        catch (Exception ex) { Model.Error = T("传输记录保存失败：") + ex.Message; }
    }

    internal Task<bool> Enqueue(TransferSpec spec) => QueueJob(new TransferJob(spec));

    internal Task<bool> QueueJob(TransferJob job)
    {
        RestoreJobs();
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs.Add(job);
        waiting.Add(job, result);
        SaveJobs();
        Pump();
        return result.Task;
    }

    internal void SetConcurrency(int value)
    {
        concurrency = Math.Clamp(value, 1, 4);
        Pump();
    }

    void Pump()
    {
        while (activeJobs < concurrency && jobs.FirstOrDefault(j => j.State == "排队" && j.Running.IsSet) is { } next)
        {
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
            if (job.Spec.Move)
                await ShellFiles.ExecuteAsync(FileAction.Move, [job.Spec.Source], job.Spec.Destination, ownerHandle);
            else await Task.Run(job.Copy);
            job.State = job.Errors.Count == 0 ? (job.Skipped == 0 ? "完成" : "含跳过") : "失败";
        }
        catch (OperationCanceledException) { job.State = "已取消"; }
        catch (Exception ex) { job.Errors.Add(ex.Message); job.State = "失败"; }
        finally
        {
            job.Time.Stop();
            FilesChanged?.Invoke(job.Spec);
            if (job.State == "完成")
                try { MikaApplication.Scheduler.TransferComplete(job.Spec); }
                catch (Exception error) { Model.Error = T("自动化事件失败") + " " + error.Message; }
            if (job.State != "失败") jobs.Remove(job);
            activeJobs--;
            if (waiting.Remove(job, out var done)) done.SetResult(job.State == "完成");
            SaveJobs();
            Pump();
        }
    }

    internal void RemoveJob(TransferJob job)
    {
        if (job.State == "运行")
        {
            if (!job.Spec.Move) job.Cancellation.Cancel();
            return;
        }
        if (waiting.Remove(job, out var result)) result.SetResult(false);
        jobs.Remove(job);
        SaveJobs();
    }

    internal Func<BrowserPane?>? OtherPane { get; set; }

    async Task TransferToFolder(Entry[] entries, bool move)
    {
        if (InUse || entries.Length == 0) return;
        interacting = true;
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ownerHandle);
            picker.FileTypeFilter.Add("*");
            var target = await picker.PickSingleFolderAsync();
            if (target != null) await Schedule(entries.Select(row => row.Path).ToArray(), target.Path, move);
        }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally { interacting = false; }
    }

    async Task CopyAcross(BrowserPane other)
    {
        if (InUse || Files.SelectedItems.Count == 0) return;
        var sources = Files.SelectedItems.Cast<Entry>().Select(e => e.Path).ToArray();
        var target = other.Model.Current;
        interacting = true;
        try
        {
            if (other.Model.InBin || other.Model.InComputer || other.Model.Searching || other.Model.Busy ||
                !await Task.Run(() => Directory.Exists(target)))
            {
                var picker = new Windows.Storage.Pickers.FolderPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, ownerHandle);
                picker.FileTypeFilter.Add("*");
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;
                target = folder.Path;
            }

            if (await Schedule(sources, target, false) && other.Model.Idle && !other.Model.Searching)
                await other.Model.RefreshCommand.ExecuteAsync(null);
        }
        catch (Exception ex) { Model.Error = T("复制失败：") + ex.Message; return; }
        finally { interacting = false; }
    }

    async Task<bool> Schedule(string[] paths, string target, bool move)
    {
        if (!move) return await Model.ModifyAsync(() => ShellFiles.ExecuteAsync(FileAction.Copy, paths, target, ownerHandle));
        var options = new TextBlock { Text = F("{0} 项 → {1}", paths.Length, target), TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            Title = T("移动 · 系统处理冲突"), Content = options, PrimaryButtonText = T("开始传输"),
            SecondaryButtonText = T("直接使用系统"), CloseButtonText = T("取消"), DefaultButton = ContentDialogButton.Close };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) return false;
        var edits = paths.Select(p => (p, Path.Combine(target, Path.GetFileName(p)))).ToArray();
        if (choice == ContentDialogResult.Secondary)
            return await Model.ModifyAsync(() => TrackEdit(T("移动"), edits,
                () => ShellFiles.ExecuteAsync(FileAction.Move, paths, target, ownerHandle)));
        var edit = await Task.Run(() => PathEdit.Capture(edits));
        var tasks = paths.Select(p => Enqueue(new(p, target, true, Conflict.KeepBoth, true, 0))).ToArray();
        Model.Status = F("已加入 {0} 个任务 · Ctrl+J 查看", tasks.Length);
        var success = (await Task.WhenAll(tasks)).All(ok => ok);
        Record(T("移动"), success && edit != null && await Task.Run(edit.WasApplied) ? edit : null);
        if (Model.Idle && !Model.Searching) await Model.RefreshCommand.ExecuteAsync(null);
        if (!success) Model.Error = T("部分任务未完成，请按 Ctrl+J 查看");
        return success;
    }
}
