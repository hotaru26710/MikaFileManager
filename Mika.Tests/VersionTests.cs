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
        string expired = Sample("expired.txt", "old");
        v.Save(expired);
        var saved = Store.List<Operation>("history").First();
        AgeSnapshot(expired);
        v.Save(file);
        Assert.False(File.Exists(saved.Target));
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

    [Theory]
    [InlineData("SAMPLE.txt")]
    [InlineData("literal-{n}.txt")]
    public void SingleRenameRecordsIdentityAndSupportsVerifiedReversal(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        var original = Sample();
        var id = FolderUsage.Inspect(original).Id;
        var selection = BatchRename.Capture([new Entry(original, false, "")]);
        var target = Path.Combine(root, name);
        var result = ShellFiles.RenameOne(selection.Single(name), Store);
        Assert.Null(result.Error);
        Assert.NotNull(result.History);
        Assert.True(LocalFiles.ExactName(target));
        var op = Store.List<Operation>("history").First();
        Assert.Equal(id, op.Identity);
        Assert.Equal(Versions.Hash(target), op.Hash);
        var versions = new Versions(Store);
        versions.Reverse(op);
        Assert.True(LocalFiles.ExactName(original));
        Assert.Throws<IOException>(() => versions.Reverse(op));
        versions.Reverse(Store.List<Operation>("history").First());
        Assert.True(LocalFiles.ExactName(target));
        Assert.Equal(id, FolderUsage.Inspect(target).Id);
    }

    [Fact]
    public void LogFailureDoesNotLoseTheCompletedRename()
    {
        if (!OperatingSystem.IsWindows()) return;
        var original = Sample();
        var unavailable = new PlatformStore(Sample("not-a-directory"));
        var selection = BatchRename.Capture([new Entry(original, false, "")]);
        var result = ShellFiles.RenameOne(selection.Single("new.txt"), unavailable);
        Assert.NotNull(result.Error);
        Assert.Equal(1, result.Completed);
        Assert.True(File.Exists(Path.Combine(root, "new.txt")));
        Assert.IsType<PathEdit>(result.History).Replay(false);
        Assert.Equal("abc", File.ReadAllText(original));
    }

    [Fact]
    public void FailedSingleRenameDoesNotAuthorizeAReverse()
    {
        if (!OperatingSystem.IsWindows()) return;
        var a = Sample();
        var b = Sample("taken.txt");
        var selected = BatchRename.Capture([new Entry(a, false, "")]);
        var result = ShellFiles.RenameOne(selected.Single(Path.GetFileName(b)), Store);
        Assert.NotNull(result.Error);
        var op = Store.List<Operation>("history").First();
        Assert.Null(op.Hash);
        Assert.Null(op.Identity);
        File.Move(a, a + ".old");
        Assert.Throws<IOException>(() => new Versions(Store).Reverse(op));
        Assert.True(File.Exists(b));
        Assert.False(File.Exists(a));
    }

    [Fact]
    public void BatchedProtectionPreservesPerFileRecoveryAndRejectsProtectedTrees()
    {
        var store = Store;
        var versions = new Versions(store);
        string a = Sample("same-a.txt"), b = Sample("same-b.txt"), c = Sample("different.txt", "other");
        string[] files = [a, b, c];
        store.Put("protected", root, root);
        Assert.Throws<IOException>(() => versions.ProtectBatch([root], "dir"));
        versions.ProtectBatch(files, "approved");
        Assert.Equal(3, store.List<Operation>("history").Count(o => o.Action == "快照"));
        foreach (var file in files) File.Delete(file);
        store.LogDeletion(FileAction.Delete, files, "", "approved", "批次返回");
        var recovery = versions.PlanDeleted("approved", default);
        Assert.Equal(3, recovery.Length);
        versions.RestoreDeleted("approved", recovery, default);
        Assert.Equal("abc", File.ReadAllText(a));
        Assert.Equal("abc", File.ReadAllText(b));
        Assert.Equal("other", File.ReadAllText(c));
    }

    [Fact]
    public void BatchedDeletionRetainsSnapshotsAndTrimsNewestOperationsInOrder()
    {
        var store = Store;
        store.SetLimit("history", 100);
        store.Log("快照", "keep", "snapshot", "保护", "备份");
        var names = Enumerable.Range(1, 152).Select(i => $"name{i}").ToArray();
        store.LogDeletion(FileAction.PermanentDelete, names, "", "memo", "stopped");
        var records = store.List<Operation>("history").ToArray();
        Assert.Equal(101, records.Length);
        Assert.Equal("keep", records[^1].Path);
        Assert.Equal(names.Reverse().Take(100), records.Take(100).Select(r => r.Path));
        Assert.All(records.Take(100), item =>
        {
            Assert.Equal("PermanentDelete", item.Action);
            Assert.Equal("memo", item.Batch);
            Assert.Equal("stopped", item.Result);
        });
        Assert.Throws<IOException>(() => new Versions(store).PlanDeleted("memo", default));
    }

    [Fact]
    public void FailedDeletionHistoryTransactionLeavesExistingRecordsIntact()
    {
        var store = Store;
        store.Log("Rename", "before", "after", "Shell", "ok");
        using var database = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(store.Root, "platform.db"), Pooling = false
        }.ToString());
        database.Open();
        using var reject = database.CreateCommand();
        reject.CommandText = """
            CREATE TRIGGER reject_fixture BEFORE INSERT ON records
            WHEN new.kind='history' AND json_extract(new.data,'$.Path')='stop'
            BEGIN SELECT RAISE(ABORT, 'fixture'); END
            """;
        reject.ExecuteNonQuery();
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            store.LogDeletion(FileAction.Delete, ["first", "stop", "last"], "", "failed", "批次返回"));
        Assert.Equal("before", Assert.Single(store.List<Operation>("history")).Path);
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
