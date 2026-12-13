using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public void ReplacedDirectoryIsInvalid()
    {
        var dir = Directory.CreateDirectory(Path.Combine(root,"folder")).FullName;
        var reference = FileReference.Capture(dir,"docs");
        Assert.True(reference.Valid());
        Directory.Move(dir,dir+"-old");
        Directory.CreateDirectory(dir);
        Assert.False(reference.Valid());
    }

    [Fact]
    public void ReferenceDoesNotFollowReplacement()
    {
        var path = Sample();
        var space = new CollectionSpace("test",root,"ext:txt",[FileReference.Capture(path,"a","b")],[]);
        Store.Put("spaces","test",space);
        File.Move(path,path+".txt");
        Sample();
        Assert.False(space.References[0].Valid());
        var match = Store.List<CollectionSpace>("spaces").Single().Resolve(Store,["a","b"],default);
        Assert.Equal(path+".txt", Assert.Single(match).Path);
        Store.Put<CollectionSpace?>("spaces","test",null);
        Assert.True(File.Exists(path));
    }
}
