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
        catch (Exception ex) { Model.Status = "传输记录读取失败：" + ex.Message; }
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
        catch (Exception ex) { Model.Status = "传输记录保存失败：" + ex.Message; }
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
                catch (Exception error) { Model.Status = "自动化事件失败 " + error.Message; }
            if (job.State != "失败") jobs.Remove(job);
            activeJobs--;
            if (waiting.Remove(job, out var done)) done.SetResult(job.State == "完成");
            SaveJobs();
            Pump();
        }
    }

    internal static ObservableCollection<TransferJob> Jobs => jobs;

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

    async Task<bool> Schedule(string[] paths, string target, bool move)
    {
        var policy = new ComboBox { Header = "同名冲突（本次所有文件）", ItemsSource = new[] { "自动改名保留两个", "跳过", "覆盖", "仅源文件更新时覆盖" }, SelectedIndex = 0 };
        var verify = new CheckBox { Content = "SHA-256 校验", IsChecked = true };
        var resume = new CheckBox { Content = "允许续传（单个普通文件，保留两份，强制校验）" };
        resume.Click += (_, _) =>
        {
            policy.IsEnabled = verify.IsEnabled = resume.IsChecked != true;
            if (resume.IsChecked == true) { policy.SelectedIndex = 0; verify.IsChecked = true; }
        };
        var speed = new NumberBox { Header = "每任务 MiB/s（0 不限）", Value = 0, Minimum = 0, Maximum = 10000 };
        var options = new StackPanel { Spacing = 8 };
        options.Children.Add(new TextBlock { Text = $"{paths.Length} 项 → {target}\n权限、备用流及特殊属性可能无法完整保留。", TextWrapping = TextWrapping.Wrap });
        if (!move)
        {
            options.Children.Add(policy);
            options.Children.Add(verify);
            if (paths.Length == 1)
            {
                options.Children.Add(resume);
                options.Children.Add(new TextBlock { Text = "续传中断后保留 .partial 文件，Ctrl+J 手动恢复。含备用流请使用默认复制。", TextWrapping = TextWrapping.Wrap });
            }
            options.Children.Add(speed);
        }
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            Title = move ? "移动 · 系统处理冲突" : "复制", Content = options, PrimaryButtonText = "开始传输",
            SecondaryButtonText = "直接使用系统", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) return false;
        if (choice == ContentDialogResult.Secondary)
            return await Model.ModifyAsync(() => ShellFiles.ExecuteAsync(move ? FileAction.Move : FileAction.Copy, paths, target, ownerHandle));
        ResumePoint? point = resume.IsChecked == true ? await Task.Run(() => ResumePoint.Capture(paths.Single())) : null;
        var tasks = paths.Select(p => Enqueue(new(p, target, move, (Conflict)policy.SelectedIndex, verify.IsChecked == true, (int)speed.Value, point))).ToArray();
        Model.Status = $"已加入 {tasks.Length} 个任务 · Ctrl+J 查看";
        var success = (await Task.WhenAll(tasks)).All(ok => ok);
        if (Model.Idle && !Model.Searching) await Model.RefreshCommand.ExecuteAsync(null);
        if (!success) Model.Status = "部分任务未完成，请按 Ctrl+J 查看";
        return success;
    }
}
