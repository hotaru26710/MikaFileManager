using Microsoft.UI.Xaml;

namespace Mika;

public partial class MikaApplication : Application
{
    Window? window;
    internal static Mika.Core.RuleScheduler Scheduler { get; private set; } = null!;
    internal static MainWindow Shell => (MainWindow)((MikaApplication)Current).window!;
    public MikaApplication()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Mika.Core.PlatformStore.Current = new(System.IO.Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Mika", "Platform"));
        window = new MainWindow();
        Scheduler = new(Mika.Core.PlatformStore.Current);
        window.Closed += (_,_) => Scheduler.Stop();
        window.Activate();
        try { Scheduler.Start(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
    }
}
