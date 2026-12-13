using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public async Task WatcherDebouncesAndStops()
    {
        var dir = Directory.CreateDirectory(Path.Combine(root,"watch")).FullName;
        var rule = new Workflow("watch",dir,"ext:txt","报告","",true);
        var scheduler = new RuleScheduler(Store);
        Store.Put("rules",rule.Name,rule);
        try
        {
            scheduler.Watch(new(rule,"修改"));
            var path = Sample("watch/a.txt");
            for (int i=0;i<5;i++) File.AppendAllText(path,"1");
            for (int i=0;i<50 && !Store.List<Operation>("history").Any();i++) await Task.Delay(100);
            scheduler.Stop(true);
            File.AppendAllText(path,"2");
            await Task.Delay(700);
            Assert.Equal("修改",Assert.Single(Store.List<Operation>("history")).Action);
            Assert.Empty(Store.List<WatchRule>("events"));
        }
        finally { scheduler.Stop(); }
    }

    [Fact]
    public void NestedConditions()
    {
        Sample();
        Sample("a.py");
        Sample("b.json");
        var rule = new Workflow("test",root,"AND(OR(ext:txt,ext:py),NOT(name:sample))","报告","");
        Assert.EndsWith("a.py",Assert.Single(rule.Plan(default)).Path);
        Assert.Throws<FormatException>(() => (rule with { Query="NOT(ext:txt,ext:py)" }).Plan(default));
    }

    [Fact]
    public void ImportIsInactiveAndNeverReplaces()
    {
        var path = Path.Combine(root,"rule.json");
        Exchange.Export(path,new Workflow("test",root,"type:file","报告","",true));
        Assert.Throws<IOException>(() => Exchange.Export(path,"overwrite"));
        Assert.False(Exchange.Rule(path).Enabled);
        var space = new CollectionSpace("test",root,"",[FileReference.Capture(path)],[]);
        Exchange.Export(path+".json",space);
        Assert.True(Exchange.Space(path+".json").References.Single().Valid());
    }

    [Fact]
    public async Task ScheduleRunsOnceAndRejectsCopy()
    {
        var dir = Directory.CreateDirectory(Path.Combine(root,"docs")).FullName;
        Sample("docs/a.txt");
        var rule = new Workflow("backup",dir,"ext:txt","快照","",true);
        var clock = DateTimeOffset.UtcNow;
        var schedule = new Schedule("backup",dir,60,clock,rule);
        var scheduler = new RuleScheduler(Store);
        Assert.Throws<IOException>(() => scheduler.Set(schedule with { Rule=rule with { Action="复制" } }));
        Store.Put("rules","backup",rule);
        Store.Put("schedules","backup",schedule);
        await scheduler.Tick(clock,default);
        await scheduler.Tick(clock.AddMinutes(1),default);
        Assert.Single(Store.List<Operation>("history"),o => o.Action=="快照");
        scheduler.Stop(true);
        Assert.Empty(Store.List<Schedule>("schedules"));
    }

    [Fact]
    public void PreviewAndCancel()
    {
        var src = Directory.CreateDirectory(Path.Combine(root,"src")).FullName;
        var dest = Directory.CreateDirectory(Path.Combine(root,"dest")).FullName;
        var path = Sample("src/a.txt");
        var rule = new Workflow("test",src,"ext:txt","复制",dest,true);
        var plan = rule.Plan(default);
        Assert.Empty(Directory.GetFiles(dest));
        Assert.Throws<IOException>(() => (rule with { Destination=src }).Plan(default));
        Assert.Throws<InvalidDataException>(() => (rule with { Action="shell" }).Plan(default));
        Assert.ThrowsAny<OperationCanceledException>(() => rule.Execute(Store,plan,new(true)));
        File.AppendAllText(path,"changed");
        Assert.Throws<IOException>(() => rule.Execute(Store,plan,default));
        Assert.Equal(1,rule.Execute(Store,rule.Plan(default),default));
        Assert.Equal("abcchanged",File.ReadAllText(plan.Single().Target));
    }
}
