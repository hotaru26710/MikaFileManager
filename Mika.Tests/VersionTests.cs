using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public void SnapshotChecks()
    {
        var path = Sample();
        Assert.Throws<IOException>(() => new Versions(Store, 1).Save(path));
        var versions = new Versions(Store);
        versions.Save(path);
        versions.Save(path);
        var op = Store.List<Operation>("history").First();
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(op.Target)!));
        Assert.Throws<IOException>(() => versions.Restore(op, path));
        File.Delete(path);
        new Versions(Store).Restore(op, path);
        Assert.Equal("abc", File.ReadAllText(path));
        File.WriteAllText(op.Target, "xyz");
        Assert.Throws<IOException>(() => versions.Verify(op));
    }

    [Fact]
    public void RetentionAndProtection()
    {
        var v = new Versions(Store);
        v.Configure(new(10,1));
        var file = Sample();
        Store.Put("protected",root,root);
        v.Protect(file);
        var op = Store.List<Operation>("history").First();
        Assert.Throws<IOException>(() => v.Protect(root));
        var expired = new string('A',64);
        var blob = Path.Combine(Path.GetDirectoryName(op.Target)!,expired);
        File.WriteAllText(blob,"old");
        Store.Put("history","old",op with { Time=DateTimeOffset.Now.AddDays(-3),Hash=expired,Target=blob });
        v.Save(file);
        Assert.False(File.Exists(blob));
        Assert.True(File.Exists(op.Target));
    }

    [Fact]
    public void BatchRestoreChecksEveryMemberBeforeWriting()
    {
        Store.Put("protected",root,root);
        string a = Sample(), b = Sample("b.txt");
        foreach (var path in new[] { a,b })
        {
            new Versions(Store).Protect(path,"batch");
            File.Delete(path);
            Store.Log("Delete",path,"","Shell","批次返回",null,"batch");
        }
        var plan = new Versions(Store).PlanDeleted("batch",default);
        Sample("b.txt","external");
        Assert.Throws<IOException>(() => new Versions(Store).RestoreDeleted("batch",plan,default));
        Assert.False(File.Exists(a));
        Assert.Equal("external",File.ReadAllText(b));
        File.Delete(b);
        new Versions(Store).RestoreDeleted("batch",plan,default);
        Assert.Equal("abc",File.ReadAllText(a));
        Assert.Equal("abc",File.ReadAllText(b));
    }

    [Fact]
    public void RestartUndo()
    {
        string a = Sample(), b = a + "2";
        File.Move(a,b);
        Store.Log("Rename", a,b,"Shell","成功", Versions.Hash(b),identity:FolderUsage.Inspect(b).Id);
        void Reverse() => new Versions(Store).Reverse(Store.List<Operation>("history").First());
        Reverse();
        Assert.True(File.Exists(a));
        Reverse();
        File.AppendAllText(b, "modified");
        Assert.Throws<IOException>(Reverse);
        File.Move(b,b+".old");
        File.WriteAllText(b,"abc");
        Assert.Throws<IOException>(Reverse);
    }
}
