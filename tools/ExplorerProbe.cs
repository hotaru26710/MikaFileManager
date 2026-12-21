using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mika;

public sealed partial class BrowserPane
{
    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProviderNative
    {
        void QueryService(in Guid service, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellBrowser browser);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowser
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();
        void QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object view);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView
    {
        void GetCurrentViewMode();
        void SetCurrentViewMode();
        void GetFolder();
        void Item();
        void ItemCount(uint flags, out int count);
    }

    static int ViewCount(object window)
    {
        Guid service = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
        ((IServiceProviderNative)window).QueryService(service, typeof(IShellBrowser).GUID, out var browser);
        browser.QueryActiveShellView(out object view);
        try
        {
            ((IFolderView)view).ItemCount(2, out int count); // SVGIO_ALLVIEW
            return count;
        }
        finally
        {
            Marshal.ReleaseComObject(view);
            Marshal.ReleaseComObject(browser);
        }
    }

    internal async Task CompareExplorer(Action<string> log)
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        var folders = new Dictionary<int, string> { [0] = root.CreateSubdirectory("start").FullName };
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        dynamic? window = null;
        var existing = new HashSet<long>();
        static bool At(dynamic w, string path) => Uri.TryCreate((string)w.LocationURL, UriKind.Absolute, out Uri? uri)
            && uri.IsFile && Path.TrimEndingDirectorySeparator(uri.LocalPath).Equals(path, StringComparison.OrdinalIgnoreCase);
        static async Task Until(Func<bool> ready, string stage)
        {
            var clock = Stopwatch.StartNew();
            while (!ready())
            {
                if (clock.Elapsed.TotalSeconds > 12) throw new TimeoutException(stage);
                await Task.Delay(5);
            }
        }
        try
        {
            foreach (int size in new[] { 100, 10000 })
            {
                var path = folders[size] = root.CreateSubdirectory($"rows-{size}").FullName;
                await Task.Run(() =>
                {
                    for (int i = 0; i < size; i++) File.Create(Path.Combine(path, $"数据{i:D6}.txt")).Dispose();
                });
            }
            foreach (dynamic w in shell.Windows()) existing.Add((long)w.HWND);
            using var launch = Process.Start(new ProcessStartInfo("explorer.exe", $"/n,\"{folders[0]}\"")
                { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            await Until(() =>
            {
                foreach (dynamic w in shell.Windows())
                    if (!existing.Contains((long)w.HWND) && At(w, folders[0])) { window = w; return true; }
                return false;
            }, "No independent Explorer test window");
            var owned = window!;
            await Until(() => ViewCount((object)owned) == 0, "Explorer initial view");
            await Model.Navigate(folders[0]);
            log($"OS={Environment.OSVersion.Version} CLR={Environment.Version} volume={root.Root.Name} poll=5ms");
            int previous = 0;
            for (int round = 0; round < 7; round++)
            {
                foreach (var count in new[] { 100, 10000 })
                {
                    string path = folders[count];
                    async Task<double> Explorer()
                    {
                        if (!At(owned, folders[previous])) throw new IOException("Explorer left the fixture");
                        var clock = Stopwatch.StartNew();
                        owned.Navigate2(path);
                        await Until(() => At(owned, path) && ViewCount((object)owned) == count, "Explorer count " + count);
                        return clock.Elapsed.TotalMilliseconds;
                    }
                    async Task<double> Mika()
                    {
                        var clock = Stopwatch.StartNew();
                        await Model.Navigate(path);
                        await Until(() => Model.Current == path && Files.Items.Count == count, "Mika count " + count);
                        return clock.Elapsed.TotalMilliseconds;
                    }
                    double m, e;
                    if (round % 2 == 0) { e = await Explorer(); m = await Mika(); }
                    else { m = await Mika(); e = await Explorer(); }
                    log($"round={round} items={count} Mika={m:F2} Explorer={e:F2}");
                    previous = count;
                    await Task.Delay(180);
                }
            }
        }
        finally
        {
            if (window is object ownedWindow && folders.Values.Any(path => At(ownedWindow, path))) ((dynamic)ownedWindow).Quit();
            await Model.Navigate(AppContext.BaseDirectory);
            // Only touch known generated zero-byte files, never recurse into unrelated content.
            await Task.Run(() =>
            {
                foreach (var (size, dir) in folders)
                {
                    for (int i = 0; i < size; i++) File.Delete(Path.Combine(dir, $"数据{i:D6}.txt"));
                    Directory.Delete(dir);
                }
                root.Delete();
            });
        }
    }
}
