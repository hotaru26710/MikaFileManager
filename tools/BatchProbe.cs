using System.Diagnostics;
using Mika.Core;

namespace Mika;

// Exercise the production paste queue with individual file jobs, not one folder job.
public sealed partial class BrowserPane
{
    internal async Task ProbeBatch(string root, Action<string> log)
    {
        var store = PlatformStore.Current ?? throw new InvalidOperationException("missing history store");
        if (!Path.GetFullPath(store.Root).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("expected an isolated profile");
        string source = Directory.CreateDirectory(Path.Combine(root, "batch-source")).FullName;
        var paths = await Task.Run(() =>
        {
            var random = new Random(73);
            var bytes = new byte[1024];
            var files = new string[1000];
            for (int i = 0; i < files.Length; i++)
            {
                random.NextBytes(bytes);
                files[i] = Path.Combine(source, $"文本-{i:D4}.bin");
                File.WriteAllBytes(files[i], bytes);
            }
            return files;
        });
        bool compareShell = File.Exists(Path.Combine(root, "compare-shell-copy"));
        log($"OS={Environment.OSVersion.Version} CLR={Environment.Version} volume={Path.GetPathRoot(root)} shell={compareShell}");
        async Task ShellCopy(int round)
        {
            var target = Directory.CreateDirectory(Path.Combine(root, $"shell-{round}")).FullName;
            await Model.Navigate(target);
            await Task.Delay(400);
            using var selection = await FileDropPackage.CreateAsync(paths, false);
            var duration = ShellCopyProbe.Copy(selection.Data, target);
            await Task.Run(() => VerifyCopies(target));
            log(FormattableString.Invariant($"shell round={round} count={paths.Length} elapsed={duration:F2}"));
        }
        void VerifyCopies(string target)
        {
            if (Directory.GetFileSystemEntries(target).Length != paths.Length)
                throw new IOException($"unexpected number of copies in {target}");
            foreach (var path in paths)
            {
                string copy = Path.Combine(target, Path.GetFileName(path));
                if (!File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(copy)))
                    throw new IOException($"content mismatch {path}");
            }
        }

        SetConcurrency(2);
        for (int round = 0; round <= 6; round++)
        {
            if (compareShell && round % 2 == 0) await ShellCopy(round);
            string target = Directory.CreateDirectory(Path.Combine(root, $"batch-{round}")).FullName;
            await Model.Navigate(target);
            await Task.Delay(400);
            var intervals = new List<double>();
            var pulse = DispatcherQueue.CreateTimer();
            pulse.Interval = TimeSpan.FromMilliseconds(16);
            var elapsed = new Stopwatch();
            double previous = 0;
            void Tick()
            {
                double now = elapsed.Elapsed.TotalMilliseconds;
                intervals.Add(now - previous);
                previous = now;
            }
            pulse.Tick += (_, _) => Tick();
            using var process = Process.GetCurrentProcess();
            var cpuBefore = process.TotalProcessorTime;
            long allocation = GC.GetTotalAllocatedBytes(true);
            elapsed.Start();
            pulse.Start();
            bool success = await Schedule(paths, target, false);
            double transfer = elapsed.Elapsed.TotalMilliseconds;
            await FlushJobsAsync();
            pulse.Stop();
            Tick();
            elapsed.Stop();
            var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            allocation = GC.GetTotalAllocatedBytes(true) - allocation;
            if (!success || Jobs.Count != 0 || NeedsJobSave || intervals.Count < 2)
                throw new IOException($"queue failed ({Jobs.Count}, {Jobs.FirstOrDefault()?.Errors.FirstOrDefault()}, {Model.Error})");
            intervals.Sort();
            double p95 = intervals[(int)Math.Ceiling(intervals.Count * .95) - 1];
            double maximum = intervals[^1];
            await Task.Run(() =>
            {
                var records = store.List<Operation>("history").Where(item => item.Source == "传输" &&
                    item.Action == "复制" && item.Result == "成功" && Path.GetDirectoryName(item.Target) == target)
                    .ToDictionary(item => item.Path, item => item.Target, StringComparer.Ordinal);
                VerifyCopies(target);
                if (records.Count != paths.Length) throw new IOException($"missing history ({records.Count})");
                foreach (var path in paths)
                {
                    var copy = Path.Combine(target, Path.GetFileName(path));
                    if (records[path] != copy) throw new IOException($"history mismatch {path}");
                }
            });
            await Task.Delay(750);
            if (Model.Current != target || Model.Entries.Length != paths.Length)
                throw new IOException($"paste view has {Model.Entries.Length} items");
            log(FormattableString.Invariant($"batch round={round} count={paths.Length} jobs={transfer:F2} saved={elapsed.Elapsed.TotalMilliseconds:F2} cpu={cpu:F2} allocated={allocation} ticks={intervals.Count} p95={p95:F2} max={maximum:F2}"));
            if (compareShell && round % 2 != 0) await ShellCopy(round);
        }
    }
}
