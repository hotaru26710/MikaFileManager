using Mika.Core;

namespace Mika.Tests;

public sealed class ComparisonTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    readonly string from, to;
    public ComparisonTests()
    {
        from = root.CreateSubdirectory("left").FullName;
        to = root.CreateSubdirectory("right").FullName;
        File.WriteAllText(Left, "source");
        File.WriteAllText(Right, "previous");
    }

    string Left => Path.Combine(from, "a.txt");
    string Right => Path.Combine(to, "a.txt");
    public void Dispose() => root.Delete(true);

    TransferJob Review(bool reverse = false, Conflict policy = Conflict.KeepBoth)
    {
        var differences = DirectoryComparison.Compare(from, to, false, default);
        var plan = DirectoryComparison.Plan(differences, reverse ? from : to, reverse, policy);
        return new(Assert.Single(plan)) { Store = null };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReviewedReplacementWorksInBothDirections(bool reverse)
    {
        var job = Review(reverse);
        Assert.Equal(Conflict.Replace, job.Spec.Conflict);
        job.Copy();
        Assert.Empty(job.Errors);
        Assert.Equal(1, job.Done);
        Assert.Equal(reverse ? "previous" : "source", File.ReadAllText(Left));
        Assert.Equal(File.ReadAllText(Left), File.ReadAllText(Right));
        Assert.Single(Directory.GetFiles(from));
        Assert.Single(Directory.GetFiles(to));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SourceOrTargetChangedSinceReviewIsNeverOverwritten(bool source, bool substitute)
    {
        var job = Review();
        var path = source ? Left : Right;
        var modified = File.GetLastWriteTimeUtc(path);
        if (substitute) File.Move(path, path + ".old");
        File.WriteAllText(path, source ? "edited" : "modified");
        File.SetLastWriteTimeUtc(path, modified);
        try { job.Copy(); }
        catch (IOException ex) { job.Fail(ex); }
        Assert.NotEmpty(job.Errors);
        Assert.Equal(source ? "previous" : "modified", File.ReadAllText(Right));
        Assert.Equal(source ? "edited" : "source", File.ReadAllText(Left));
        Assert.Empty(Directory.GetFiles(to, ".mika-*"));
        Assert.False(job.CanRetry);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public void IdenticalMetadataCannotAuthorizeChangedContents(bool source, bool named, bool reverse)
    {
        var path = source != reverse ? Left : Right;
        if (named) File.WriteAllText(path + ":notes", "before");
        var spec = Review(reverse).Spec;
        var proof = spec.Review!;
        var changed = named ? path + ":notes" : path;
        var edit = new string('X', File.ReadAllText(changed).Length);
        File.WriteAllText(changed, edit);

        // Simulate a filesystem returning the exact same metadata for both revisions.
        FileRevision version;
        using (var file = TransferJob.OpenItem(path)) version = TransferJob.Revision(file);
        proof = source ? proof with { Source = proof.Source with { Version = version } }
                       : proof with { Target = proof.Target with { Version = version } };
        var job = new TransferJob(spec with { Review = proof, Verify = false }) { Store = null };
        TransferJob.PrepareBatch([job]);
        job.Copy();
        Assert.NotEmpty(job.Errors);
        Assert.False(job.CanRetry);
        Assert.Equal(0, job.Done);
        Assert.Equal(edit, File.ReadAllText(changed));
        Assert.Equal(changed == Left ? edit : "source", File.ReadAllText(Left));
        Assert.Equal(changed == Right ? edit : "previous", File.ReadAllText(Right));
        Assert.Empty(Directory.GetFiles(root.FullName, ".mika-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContentComparisonIncludesNamedStreamsAndCopiesThem(bool reverse)
    {
        File.WriteAllText(Right, "source");
        File.WriteAllText(Left + ":notes", "LEFT");
        File.WriteAllText(Right + ":notes", "RGHT");
        File.SetLastWriteTimeUtc(Right, File.GetLastWriteTimeUtc(Left));
        Assert.Empty(DirectoryComparison.Compare(from, to, false, default));
        var difference = Assert.Single(DirectoryComparison.Compare(from, to, true, default));
        Assert.Equal("内容不同", difference.Reason);
        var plan = DirectoryComparison.Plan([difference], reverse ? from : to, reverse, Conflict.KeepBoth);
        var job = new TransferJob(Assert.Single(plan)) { Store = null };
        job.Copy();
        Assert.Empty(job.Errors);
        Assert.Equal(1, job.Done);
        Assert.Equal(reverse ? "RGHT" : "LEFT", File.ReadAllText(Left + ":notes"));
        Assert.Equal(File.ReadAllText(Left + ":notes"), File.ReadAllText(Right + ":notes"));
        Assert.Empty(Directory.GetFiles(root.FullName, ".mika-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void UnreadableRevisionCannotAuthorizeReplacementOrClaimHashEquality()
    {
        File.WriteAllText(Right, "source");
        File.SetLastWriteTimeUtc(Left, DateTime.UtcNow.AddDays(-2));
        using var unavailable = File.Open(Right, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        var diff = Assert.Single(DirectoryComparison.Compare(from, to, false, default));
        Assert.Null(diff.Review);
        Assert.Throws<IOException>(() => DirectoryComparison.Plan([diff], to, false, Conflict.KeepBoth));
        Assert.Throws<IOException>(() => DirectoryComparison.Compare(from, to, true, default));
    }

    [Theory]
    [InlineData(Conflict.KeepBoth)]
    [InlineData(Conflict.Skip)]
    [InlineData(Conflict.Ask)]
    public void FileArrivingAfterComparisonFollowsNormalConflictPolicy(Conflict policy)
    {
        File.Delete(Right);
        var job = Review(policy: policy);
        Assert.Equal(policy, job.Spec.Conflict);
        File.WriteAllText(Right, "arrived");
        if (policy == Conflict.Ask) Assert.Throws<TransferConflictException>(job.Copy);
        else job.Copy();
        Assert.Equal("arrived", File.ReadAllText(Right));
        Assert.Equal(policy == Conflict.KeepBoth ? 2 : 1, Directory.GetFiles(to).Length);
    }

    [Fact]
    public void CanceledFinalCheckNeverMovesTheOriginalAndReleasesHandles()
    {
        var job = Review();
        bool published = false;
        using var temp = TransferJob.OpenItem(Left, 0x10000, FileShare.Read);
        job.Cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            job.ReplaceChecked(temp, Right, job.Spec.Review!.Target, ref published));
        Assert.False(published);
        Assert.Equal("previous", File.ReadAllText(Right));
        using var exclusive = File.Open(Right, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Single(Directory.GetFiles(to));
    }

    [Fact]
    public void FailedPublicationRestoresOriginalName()
    {
        var job = Review();
        var previous = FolderUsage.Inspect(Right).Id;
        using var unrenamable = File.OpenHandle(Left, FileMode.Open, FileAccess.Read, FileShare.Read);
        bool published = false;
        Assert.Throws<System.ComponentModel.Win32Exception>(() =>
            job.ReplaceChecked(unrenamable, Right, job.Spec.Review!.Target, ref published));
        Assert.False(published);
        Assert.Equal(previous, FolderUsage.Inspect(Right).Id);
        Assert.Equal("previous", File.ReadAllText(Right));
        Assert.Single(Directory.GetFiles(to));
    }

    [Fact]
    public async Task ChangedWhileCopyingLargeFileDoesNotReplaceNewerData()
    {
        File.WriteAllBytes(Left, new byte[2 * 1024 * 1024]);
        var job = new TransferJob(Review().Spec with { LimitMiB = 1 }) { Store = null };
        var run = Task.Run(job.Copy);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => job.Bytes > 0, 5000));
            File.WriteAllText(Right, "new contents");
        }
        finally { await run; }
        Assert.NotEmpty(job.Errors);
        Assert.Equal("new contents", File.ReadAllText(Right));
        Assert.Single(Directory.GetFiles(to));
    }

    [Fact]
    public async Task ReviewPermissionExpiresOnRestart()
    {
        var job = Review();
        TransferJob.PrepareBatch([job]);
        var journal = new TransferJournal(Path.Combine(root.FullName, "queue.json"));
        journal.Load();
        await journal.SaveAsync([job]);
        var retry = Assert.Single(Assert.Single(journal.Load()).RetryJobs());
        Assert.Equal(Conflict.KeepBoth, retry.Spec.Conflict);
        Assert.Null(retry.Spec.Review);
        retry.Copy();
        Assert.Equal("previous", File.ReadAllText(Right));
        Assert.Equal(2, Directory.GetFiles(to).Length);
    }
}
