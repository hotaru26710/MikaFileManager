using System.Diagnostics;
using Windows.Storage;
using Windows.ApplicationModel.DataTransfer;

namespace Mika;

public sealed partial class BrowserPane
{
    internal async Task ProbeSelection(string root, Action<string> log)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "selection")).FullName;
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.Combine(directory, "文件夹"));
            for (int i = 1; i < 1000; i++)
                File.WriteAllBytes(Path.Combine(directory, $"文件-{i:D4}.txt"), []);
        });
        await Model.Navigate(directory);
        Files.SelectAll();
        await Task.Delay(300);
        for (int round = 0; round < 7; round++)
        {
            if (round % 2 == 0) await Measure(round, "winrt");
            await Measure(round, "copy");
            await Measure(round, "cut");
            if (round % 2 != 0) await Measure(round, "winrt");
        }

        async Task Measure(int round, string mode)
        {
            await Task.Delay(50);
            var t = Stopwatch.StartNew();
            var rows = SelectedRows();
            double selected = t.Elapsed.TotalMilliseconds;
            double created;
            string[] paths;
            if (mode == "winrt")
            {
                // The previous serial WinRT implementation. Do not publish to the desktop.
                var items = new List<IStorageItem>(rows.Length);
                foreach (var entry in rows)
                {
                    IStorageItem item = entry.Folder ? await StorageFolder.GetFolderFromPathAsync(entry.Path)
                        : await StorageFile.GetFileFromPathAsync(entry.Path);
                    items.Add(item);
                }
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetStorageItems(items.ToArray(), false);
                created = t.Elapsed.TotalMilliseconds;
                paths = (await package.GetView().GetStorageItemsAsync()).Select(item => item.Path).ToArray();
                GC.KeepAlive(package);
            }
            else
            {
                bool move = mode == "cut";
                var selection = await PrepareSelection(rows, move);
                created = t.Elapsed.TotalMilliseconds;
                paths = selection.Paths;
                using (selection.Package) ClipboardProbe.Verify(selection.Package.Data, paths, move);
                if (move && selection.CutIds?.Length != rows.Length) throw new IOException("missing IDs");
            }
            double total = t.Elapsed.TotalMilliseconds;
            if (rows.Length != 1000 || !rows.Select(i => i.Path).SequenceEqual(paths))
                throw new IOException("selection or package order mismatch");
            log(FormattableString.Invariant($"selection round={round} mode={mode} count={rows.Length} capture={selected:F3} ready={created:F3} read={total:F3}"));
        }
    }
}
