using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public void SnapshotsDoNotMixNamedStreamsOfIdenticalMainData()
    {
        var versions = new Versions(Store);
        string a = Sample("a.txt"), b = Sample("b.txt");
        File.WriteAllText(a + ":note", "from A");
        File.WriteAllText(a + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        File.WriteAllText(b + ":note", "from B");
        versions.Save(a);
        versions.Save(b);
        var ops = Store.List<Operation>("history").Where(op => op.Action == "快照").ToArray();
        var copy = Path.Combine(root, "restored.txt");
        versions.Restore(ops.Single(op => op.Path == b), copy);
        Assert.Equal("from B", File.ReadAllText(copy + ":note"));
        Assert.Equal([":note:$DATA"], TransferJob.NamedStreams(copy));
        Assert.NotEqual(ops[0].Target, ops[1].Target);
    }

    void AgeSnapshot(string path)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Store.Root, "platform.db"), Pooling = false
        }.ToString());
        db.Open();
        using var update = db.CreateCommand();
        update.CommandText = """
            UPDATE records SET data=json_set(data,'$.Time',$time) WHERE kind='history'
            AND json_extract(data,'$.Path')=$path AND json_extract(data,'$.Action')='快照'
            """;
        update.Parameters.AddWithValue("$path", path);
        update.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.AddDays(-3).ToString("O"));
        Assert.True(update.ExecuteNonQuery() > 0);
    }

    [Fact]
    public void SnapshotsDeduplicateOnlyCompleteContentAndRestoreEachTimestamp()
    {
        var versions = new Versions(Store);
        string a = Sample("a.txt"), b = Sample("b.txt");
        File.WriteAllBytes(a + ":empty", []);
        File.WriteAllText(a + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        File.WriteAllText(b + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        File.WriteAllBytes(b + ":empty", []);
        var day = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(a, day);
        File.SetLastWriteTimeUtc(b, day.AddDays(1));
        versions.Save(a);
        versions.Save(b);
        var ops = Store.List<Operation>("history").ToArray();
        Assert.Equal(ops[0].Target, ops[1].Target);
        Assert.NotNull(ops[0].Snapshot);
        foreach (var item in ops)
        {
            string copy = item.Path + ".copy";
            new Versions(Store).Restore(item, copy);
            Assert.Equal(File.GetLastWriteTimeUtc(item.Path), File.GetLastWriteTimeUtc(copy));
            Assert.Empty(File.ReadAllBytes(copy + ":empty"));
            Assert.Equal(File.ReadAllText(item.Path + ":Zone.Identifier"), File.ReadAllText(copy + ":Zone.Identifier"));
        }
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("added")]
    [InlineData("removed")]
    public void SnapshotStreamChangesBlockRestoreAndExpiry(string change)
    {
        var versions = new Versions(Store);
        var path = Sample();
        File.WriteAllText(path + ":note", "one");
        versions.Save(path);
        var op = Store.List<Operation>("history").First();
        if (change == "removed") File.Delete(op.Target + ":note");
        else File.WriteAllText(op.Target + (change == "added" ? ":more" : ":note"), "two");
        Assert.Throws<IOException>(() => versions.Verify(op));
        var restore = path + ".restored";
        Assert.Throws<IOException>(() => versions.Restore(op, restore));
        Assert.False(File.Exists(restore));
        AgeSnapshot(path);
        versions.Configure(new(10, 1));
        versions.Save(Sample("second.txt", "other"));
        Assert.True(File.Exists(op.Target));
        Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public void SnapshotCapacityCoversEveryStreamAndCountsSharedDataOnce()
    {
        string a = Sample("a.txt"), b = Sample("b.txt", "xyz");
        File.WriteAllBytes(a + ":meta", new byte[10]);
        Assert.Throws<IOException>(() => new Versions(Store, 12).Save(a));
        var versions = new Versions(Store, 13);
        versions.Save(a);
        versions.Save(a);
        Assert.Throws<IOException>(() => versions.Save(b));
        new Versions(Store, 16).Save(b);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Store.Root, "versions")).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SnapshotLegacyRestoresVerifiedBytesWithoutLeakingUnverifiedStreams(bool zone)
    {
        var file = Sample();
        string hash = Versions.Hash(file);
        var vault = Directory.CreateDirectory(Path.Combine(Store.Root, "versions")).FullName;
        string blob = Path.Combine(vault, hash);
        File.Copy(file, blob);
        File.WriteAllText(blob + ":other", "private");
        if (zone) File.WriteAllText(blob + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=private\r\n");
        Store.Log("快照", file, blob, "手动", "主数据流已保存", hash);
        var legacy = Store.List<Operation>("history").Single();
        Assert.Null(legacy.Snapshot);
        string copy = file + ".restored";
        var versions = new Versions(Store);
        versions.Restore(legacy, copy);
        Assert.Equal(File.ReadAllText(file), File.ReadAllText(copy));
        if (zone)
        {
            Assert.Equal("[ZoneTransfer]\r\nZoneId=4\r\n", File.ReadAllText(copy + ":Zone.Identifier"));
            Assert.Equal([":Zone.Identifier:$DATA"], TransferJob.NamedStreams(copy));
        }
        else Assert.Empty(TransferJob.NamedStreams(copy));
        AgeSnapshot(file);
        versions.Configure(new(10, 1));
        versions.Save(file);
        Assert.Equal("private", File.ReadAllText(blob + ":other"));
        Assert.NotEqual(blob, Store.List<Operation>("history").First().Target);
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("different")]
    [InlineData("unverified")]
    public void SnapshotRetentionKeepsUnverifiedOrReplacedBackup(string change)
    {
        var versions = new Versions(Store);
        var source = Sample();
        versions.Save(source);
        var op = Store.List<Operation>("history").First();
        string keep = op.Target;
        if (change == "unverified")
        {
            string hash = new('A', 64);
            keep = Path.Combine(Path.GetDirectoryName(op.Target)!, hash);
            File.WriteAllText(keep, "old");
            Store.Put("history", "old", op with { Target = keep, Hash = hash, Snapshot = null });
        }
        else if (change == "replaced")
        {
            File.Move(keep, keep + ".prior");
            File.Copy(source, keep);
        }
        else File.WriteAllText(keep, "xyz");
        AgeSnapshot(source);
        versions.Configure(new(10, 1));
        versions.Save(Sample("next", "after"));
        Assert.True(File.Exists(keep));
    }

    [Fact]
    public void SnapshotPublicationRefusesLateArrivalAndCancellation()
    {
        var path = Sample();
        using var source = new SnapshotFile(path, default);
        var later = Sample("new", "late");
        Assert.Throws<IOException>(() => source.Publish(later, source.Revision.Modified, default));
        Assert.Equal("late", File.ReadAllText(later));
        var stop = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => source.Publish(path + ".copy", source.Revision.Modified, stop));
        Assert.Throws<OperationCanceledException>(() => new Versions(Store).Save(path, token: stop));
        Assert.Equal(2, Directory.GetFileSystemEntries(root).Length);
    }

    [Fact]
    public void SnapshotBatchCancellationKeepsOnlyCompletedReceipts()
    {
        Store.Put("protected", root, root);
        var files = new[] { Sample("a"), Sample("b"), Sample("c") };
        using var stop = new CancellationTokenSource();
        var versions = new Versions(Store);
        var canceled = Assert.Throws<OperationCanceledException>(() =>
            versions.ProtectBatch(files, "cut", stop.Token, (done, total) =>
            {
                Assert.Equal(3, total);
                if (done == 1) stop.Cancel();
            }));
        Assert.Equal(stop.Token, canceled.CancellationToken);
        var saved = Assert.Single(Store.List<Operation>("history"));
        Assert.Equal(files[0], saved.Path);
        Assert.Equal(saved.Target, versions.Verify(saved));
        Assert.All(files, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void SnapshotBatchAccountsForDuplicatesAcrossTransactionsAndStopsAtCapacity()
    {
        var paths = Enumerable.Range(0, 65).Select(i => Sample($"{i}")).Append(Sample("large", "extra")).ToArray();
        Store.Put("protected", root, root);
        var versions = new Versions(Store, 3);
        Assert.Throws<IOException>(() => versions.ProtectBatch(paths, "partial"));
        var history = Store.List<Operation>("history").ToArray();
        Assert.Equal(65, history.Length);
        Assert.Equal(paths.Take(65).Reverse(), history.Select(op => op.Path));
        Assert.Single(history.Select(item => item.Target).Distinct());
        Assert.All(paths, path => Assert.True(File.Exists(path)));
        Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public void SnapshotBatchCannotProceedWhenHistoryTransactionFails()
    {
        var paths = new[] { Sample("first"), Sample("second", "new") };
        Store.Put("protected", root, root);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Store.Root, "platform.db"), Pooling = false
        }.ToString());
        db.Open();
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER stop_snapshots BEFORE INSERT ON records
                WHEN new.kind='history' AND json_extract(new.data,'$.Path') LIKE '%second'
                BEGIN SELECT RAISE(ABORT, 'snapshot test'); END
                """;
            command.ExecuteNonQuery();
        }
        var versions = new Versions(Store);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => versions.ProtectBatch(paths, "rejected"));
        Assert.Empty(Store.List<Operation>("history"));
        Assert.All(paths, path => Assert.True(File.Exists(path)));
        using (var command = db.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER stop_snapshots";
            command.ExecuteNonQuery();
        }
        var records = versions.ProtectBatch(paths, "retry");
        Assert.Equal(2, records.Length);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Store.Root, "versions")).Length);
        Assert.All(records, op => Assert.Equal(op.Target, versions.Verify(op)));
    }
}
