using System.Text.Json;
using Mika.Core;

namespace Mika.Tests;

public sealed class TransferJournalTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    string FileName => Path.Combine(root.FullName, "queue.json");
    TransferSpec Spec => new(Path.Combine(root.FullName, "item"), root.FullName, false, Conflict.KeepBoth, true, 0);
    public void Dispose() => root.Delete(true);

    [Fact]
    public async Task LoadNeverRunsInterruptedJobsAndRetainsFailures()
    {
        var journal = new TransferJournal(FileName);
        Assert.Empty(journal.Load());
        var failed = new TransferJob(Spec) { State = "失败" };
        failed.Errors.Add("locked");
        failed.FailedFiles.Add(Spec);
        var running = new TransferJob(Spec) { State = "运行", Bytes = 120, Total = 200 };
        running.Errors.Add("in progress");
        await journal.SaveAsync([running, failed, new(Spec) { State = "完成" },
            new(Spec) { State = "排队" }, new(Spec with { Conflict = Conflict.Ask }) { State = "等待选择" }]);
        var rows = new TransferJournal(FileName).Load();
        Assert.Equal(4, rows.Length);
        Assert.All(rows.Where(j => j != rows[1]), j => Assert.Equal("待确认恢复", j.State));
        Assert.Equal(120, rows[0].Bytes);
        Assert.Empty(rows[0].Errors);
        Assert.Equal("locked", Assert.Single(rows[1].Errors));
        Assert.Equal(Spec, Assert.Single(rows[1].FailedFiles));
        Assert.Equal(Conflict.Ask, rows[3].Spec.Conflict);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveredTransferRejectsSubstitutedEndpoints(bool changeSource)
    {
        var destination = root.CreateSubdirectory("out").FullName;
        var job = new TransferJob(Spec with { Destination = destination, Move = true });
        File.WriteAllText(Spec.Source, "original");
        TransferJob.PrepareBatch([job]);
        var journal = new TransferJournal(FileName);
        journal.Load();
        await journal.SaveAsync([job]);
        var restored = Assert.Single(journal.Load());
        var retry = Assert.Single(restored.RetryJobs());
        if (changeSource)
        {
            File.Move(Spec.Source, Spec.Source + ".old");
            File.WriteAllText(Spec.Source, "other");
        }
        else
        {
            Directory.Move(destination, destination + ".old");
            Directory.CreateDirectory(destination);
        }
        retry.Fail(Assert.Throws<IOException>(retry.Run));
        Assert.Empty(retry.RetryJobs());
        Assert.Equal(changeSource ? "other" : "original", File.ReadAllText(Spec.Source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        await journal.SaveAsync([retry]);
        Assert.Empty(Assert.Single(journal.Load()).RetryJobs());
    }

    [Fact]
    public async Task UnidentifiedLegacyRecordsAreVisibleButCannotBeReplayed()
    {
        var journal = new TransferJournal(FileName);
        journal.Load();
        await journal.SaveAsync([new(Spec with { Move = true }) { State = "排队" }]);
        var row = Assert.Single(journal.Load());
        Assert.Equal("待确认恢复", row.State);
        Assert.Empty(row.RetryJobs());
    }

    [Fact]
    public void PartialFailureFollowedByFatalErrorDoesNotOfferIncompleteRetry()
    {
        File.WriteAllText(Spec.Source, "a");
        var job = new TransferJob(Spec);
        TransferJob.PrepareBatch([job]);
        job.FailedFiles.Add(job.Spec);
        job.Fail(new IOException("parent is unavailable"));
        Assert.False(job.CanRetry);
        Assert.Empty(job.RetryJobs());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("[{}]")]
    public async Task CorruptJournalCannotBeOverwritten(string content)
    {
        File.WriteAllText(FileName, content);
        var journal = new TransferJournal(FileName);
        Assert.Throws<JsonException>(() => journal.Load());
        await Assert.ThrowsAsync<IOException>(() => journal.SaveAsync([]));
        Assert.Equal(content, File.ReadAllText(FileName));
    }

    [Fact]
    public async Task LatestSnapshotAlwaysWins()
    {
        var journal = new TransferJournal(FileName);
        journal.Load();
        var batch = Enumerable.Range(1, 1000).Select(i => new TransferJob(Spec) { Bytes = i }).ToArray();
        await Task.WhenAll(journal.SaveAsync(batch), journal.SaveAsync([]), journal.SaveAsync([batch[^1]]));
        Assert.Equal(1000, Assert.Single(journal.Load()).Bytes);
        Assert.Single(root.GetFiles());
    }
}
