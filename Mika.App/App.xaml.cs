using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using ILaunchActivatedEventArgs = Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs;

namespace Mika;

public partial class MikaApplication : Application
{
    internal static readonly List<MainWindow> WindowsOpen = [];
    internal static Mika.Core.RuleScheduler Scheduler { get; private set; } = null!;
    internal static MainWindow Shell => WindowsOpen[^1];

    internal static void OpenWindow(string? path)
    {
        var window = new MainWindow(path);
        WindowsOpen.Add(window);
        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated || !WindowsOpen.Remove(window)) return;
            WindowsOpen.Add(window);
        };
        window.Closed += (_, _) =>
        {
            WindowsOpen.Remove(window);
            if (WindowsOpen.Count == 0) Scheduler.Stop();
        };
        window.Activate();
    }
    public MikaApplication()
    {
        Mika.Core.UiText.Initialize(Windows.System.UserProfile.GlobalizationPreferences.Languages);
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        try
        {
            var instance = AppInstance.FindOrRegisterForKey("Mika.OpenFolder");
            if (instance.IsCurrent)
            {
                instance.Activated += (_, activation) =>
                {
                    if (activation.Data is not ILaunchActivatedEventArgs launch) return;
                    const string flag = "--open-folder ";
                    var command = launch.Arguments;
                    int offset = command.IndexOf(flag, StringComparison.Ordinal);
                    if (offset < 0) return;
                    var folder = command[(offset + flag.Length)..].Trim().Trim('"');
                    if (!Path.IsPathFullyQualified(folder) || folder.Contains('"')) return;
                    queue.TryEnqueue(() =>
                    {
                        if (WindowsOpen.Count != 0) Shell.OpenExternalFolder(folder);
                    });
                };
            }
            else if (Environment.GetCommandLineArgs() is [_, "--open-folder", var folder] && Path.IsPathFullyQualified(folder))
            {
                await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                Exit();
                return;
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("使用独立窗口打开：{0}", ex.Message); }
        Mika.Core.PlatformStore.Current = new(System.IO.Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Mika", "Platform"));
        Scheduler = new(Mika.Core.PlatformStore.Current);
        OpenWindow(null);
        try { Scheduler.Start(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
    }
}
