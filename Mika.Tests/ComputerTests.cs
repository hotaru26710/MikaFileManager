using Mika.Core;

namespace Mika.Tests;

public sealed class ComputerTests
{
    [Fact]
    public async Task ComputerParticipatesInHistoryRefreshAndWorkspaceRestore()
    {
        var browser = new Browser(new());
        await browser.Navigate(Browser.Computer);
        Assert.True(browser.InComputer);
        Assert.Empty(browser.Entries);
        Assert.Empty(browser.Error);
        await browser.Navigate(AppContext.BaseDirectory);
        Assert.False(browser.InComputer);
        Assert.True(browser.CanBack);
        await browser.BackCommand.ExecuteAsync(null);
        Assert.True(browser.InComputer);
        Assert.False(browser.CanBack);
        await browser.RefreshCommand.ExecuteAsync(null);
        Assert.True(browser.CanForward);
        var restored = new Browser(new());
        await restored.Restore(browser.Snapshot());
        Assert.True(restored.InComputer);
        await restored.ForwardCommand.ExecuteAsync(null);
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), restored.Current);
        Assert.Empty(restored.Error);
    }

    [Fact]
    public void ComputerIsAnExplicitVirtualLocation()
    {
        Assert.True(Browser.IsLocation(Browser.Computer));
        Assert.False(Browser.IsLocation("此电脑/relative"));
        Assert.False(Browser.IsLocation("relative"));
        Assert.Equal(Browser.Computer, new ManagerSettings().StartPath());
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            new ManagerSettings(Startup: StartFolder.Home).StartPath());
    }

    [Fact]
    public void CapacityShowsRemainingAndTotalAndMarksLowSpace()
    {
        const long gb = 1L << 30;
        var volume = new VolumeInfo(@"C:\", "系统", 100 * gb, 10 * gb);
        Assert.True(volume.Ready);
        Assert.Equal("系统 (C:)", volume.Title);
        Assert.Contains("剩余 10 GB", volume.Summary);
        Assert.Contains("总计 100 GB", volume.Summary);
        Assert.Contains("空间不足", volume.Accessible);
        Assert.DoesNotContain("空间不足", (volume with { Free = 11 * gb }).Accessible);
        Assert.Equal(0.9, volume.Used, 6);
    }

    [Fact]
    public void RedAreaAndIntensityIncreaseAsFreeSpaceFalls()
    {
        var empty = new VolumeInfo("D:", "资料", 100, 100);
        Assert.Equal(0, empty.Redness);
        Assert.Equal(1, empty.GradientEnd);
        var previous = empty;
        for (int free = 99; free >= 0; free--)
        {
            var next = empty with { Free = free };
            Assert.True(next.Used > previous.Used);
            Assert.InRange(next.Redness, previous.Redness, 1);
            Assert.InRange(next.GradientEnd, 0, previous.GradientEnd);
            Assert.Equal(free <= 10, next.Low);
            previous = next;
        }
        Assert.Equal(1, previous.Redness);
        Assert.True(previous.GradientEnd < .2);
        Assert.Equal(1, previous.Used);
    }

    [Fact]
    public void MountedVolumeReadsActualDriveCapacity()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        var volume = VolumeInfo.Read(root);
        Assert.True(volume.Ready, volume.Status);
        Assert.Equal(new DriveInfo(root).TotalSize, volume.Total);
        Assert.InRange(volume.Free, 0L, volume.Total);
        Assert.InRange(volume.Used, 0d, 1d);
    }

    [Fact]
    public void UnavailableVolumeNeverShowsFullOrLow()
    {
        var offline = new VolumeInfo("X:", "光驱", 0, 0, "未就绪");
        Assert.False(offline.Ready);
        Assert.False(offline.Low);
        Assert.Equal(0, offline.Used);
        Assert.Equal("", offline.Percent);
        Assert.Equal("未就绪", offline.Summary);
    }
}
