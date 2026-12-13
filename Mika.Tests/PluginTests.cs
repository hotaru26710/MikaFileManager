using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public void PluginCompatibility()
    {
        var plugin = FilterPlugin.Read(Path.Combine(AppContext.BaseDirectory,"python.json"));
        Assert.Throws<InvalidDataException>(() => (plugin with { Api=2 }).Validate());
        Assert.Throws<InvalidDataException>(() => (plugin with { Permissions=["network"] }).Validate());
        var filter = new InstalledFilter(plugin,false);
        Assert.Throws<UnauthorizedAccessException>(() => filter.Run(root,Store,default));
        Store.Put("plugins",plugin.Id,filter with { Granted=true });
        Sample("app.py");
        Sample();
        Assert.Equal("app.py",Assert.Single(Store.List<InstalledFilter>("plugins").Single().Run(root,Store,default)).Name);
    }
}
