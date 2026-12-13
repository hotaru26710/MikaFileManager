using Mika.Core;
using System.Runtime.InteropServices;

namespace Mika.Tests;

public partial class PlatformTests
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    static extern bool CreateHardLinkW(string link, string source, nint security);

    [Fact]
    public void PredictionsRequireHistory()
    {
        var now = new SpaceSample(root,DateTimeOffset.UtcNow,100,100,900,1000);
        Assert.Null(now.DaysLeft(now));
        Assert.Null(now.DaysLeft(now with { Time=now.Time.AddDays(-1),Free=800 }));
        Assert.Equal(9d,now.DaysLeft(now with { Time=now.Time.AddDays(-1),Free=1000 }));
    }

    [Fact]
    public void PerceptualDifference()
    {
        var pixels = new byte[72];
        var a = PhotoHash.Compute(pixels);
        pixels[0] = 255;
        Assert.Equal(63/64d,PhotoHash.Similarity(a,PhotoHash.Compute(pixels)));
    }

    [Fact]
    public void PlanRechecksContent()
    {
        var first = Sample();
        var second = Sample("copy");
        var group = DiskReport.Scan(Store,root,default).Duplicates(default).Single();
        var keep = DiskReport.Keep(group,"指定文件",first);
        Assert.Equal(second,DiskReport.VerifyPlan(group,keep,default).Single().Path);
        File.WriteAllText(second,"abd");
        Assert.Throws<IOException>(() => DiskReport.VerifyPlan(group,keep,default));
    }

    [Fact]
    public void DistinctAllocation()
    {
        var file = Sample();
        Assert.True(CreateHardLinkW(file + "alias", file, 0));
        Sample("different","abd");
        Sample("copy");
        var report = DiskReport.Scan(Store,root,default);
        Assert.Equal(9, report.Files.Sum(f => f.Bytes));
        Assert.Equal(2, report.Duplicates(default).Single().Length);
    }
}
