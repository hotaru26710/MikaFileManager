using Mika.Core;

namespace Mika.Tests;

public sealed class TransferTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    string Output => root.CreateSubdirectory("target").FullName;
    string Source(string name, string text)
    {
        string path = Path.Combine(root.FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData(Conflict.KeepBoth)]
    [InlineData(Conflict.Skip)]
    public void BatchChoiceCannotDropUnopposedFilesOrAuthorizeReplacement(Conflict choice)
    {
        var file = Source("free", "ok");
        var job = new TransferJob(new(file, Output, false, Conflict.Ask, true, 0));
        Assert.Throws<InvalidOperationException>(() => job.ResolveConflict(Conflict.Replace));
        job.ResolveConflict(choice);
        job.Copy();
        Assert.Equal("ok", File.ReadAllText(Path.Combine(Output, "free")));
        Assert.Equal(0, job.Skipped);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void AskOnlyStopsAtAnActualConflict(bool move, bool folder)
    {
        string path = folder ? root.CreateSubdirectory("item").FullName : Source("item", "new");
        var existing = Path.Combine(Output, "item");
        File.WriteAllText(existing, "old");
        var job = new TransferJob(new(path, Output, move, Conflict.Ask, true, 0));
        Assert.Throws<TransferConflictException>(job.Run);
        Assert.True(Path.Exists(path));
        job.State = "等待选择";
        Assert.Throws<InvalidOperationException>(() => job.ResolveConflict(Conflict.Replace));
        job.ResolveConflict(Conflict.KeepBoth);
        job.Run();
        Assert.Empty(job.Errors);
        Assert.Equal("old", File.ReadAllText(existing));
        Assert.True(Path.Exists(Path.Combine(Output, "item (2)")));
        Assert.Equal(!move, Path.Exists(path));
        var unopposed = Source("another", "hello");
        var next = new TransferJob(new(unopposed, Output, move, Conflict.Ask, true, 0));
        next.Run();
        Assert.Empty(next.Errors);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(Output, "another")));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ResolvingConflictNeverActsOnReplacement(bool move, bool folder)
    {
        var source = folder ? root.CreateSubdirectory("item").FullName : Source("item", "first");
        var target = Path.Combine(Output, "item");
        File.WriteAllText(target, "old");
        var job = new TransferJob(new(source, Output, move, Conflict.Ask, true, 0));
        Assert.Throws<TransferConflictException>(job.Run);
        if (folder)
        {
            Directory.Move(source, source + ".old");
            Directory.CreateDirectory(source);
        }
        else
        {
            File.Move(source, source + ".old");
            File.WriteAllText(source, "other");
        }
        job.State = "等待选择";
        job.ResolveConflict(Conflict.KeepBoth);
        job.Fail(Assert.Throws<IOException>(job.Run));
        Assert.Empty(job.RetryJobs());
        Assert.True(Path.Exists(source));
        Assert.True(Path.Exists(source + ".old"));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Single(Directory.GetFileSystemEntries(Output));
    }

    [Fact]
    public void RetryOfLockedChildCannotMoveOrCopyReplacement()
    {
        var folder = root.CreateSubdirectory("from");
        var file = Source(@"from\busy", "first");
        var job = new TransferJob(new(folder.FullName, Output, false, Conflict.KeepBoth, true, 0));
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) job.Run();
        job.State = "失败";
        var retry = Assert.Single(job.RetryJobs());
        File.Move(file, file + ".old");
        File.WriteAllText(file, "other");
        Assert.Throws<IOException>(retry.Run);
        Assert.Empty(Directory.GetFiles(Path.Combine(Output, "from")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParallelNumberingPreservesAllSourcesAndReusesGapsInANewBatch(bool move)
    {
        var target = Output;
        string At(int n) => Path.Combine(target, n == 1 ? "a.txt" : $"a ({n}).txt");
        File.WriteAllText(At(1), "original");
        File.WriteAllText(At(2), "existing");
        Directory.CreateDirectory(At(4));
        var batch = Enumerable.Range(0, 48).Select(i =>
        {
            var source = Path.Combine(root.CreateSubdirectory($"source-{i}").FullName, "a.txt");
            File.WriteAllText(source, $"file-{i}");
            return new TransferJob(new(source, target, move, Conflict.KeepBoth, true, 0));
        }).ToArray();
        TransferJob.PrepareBatch(batch);
        Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = 4 }, job => job.Run());
        Assert.Equal(48, batch.Select(j => j.ResultPath).Distinct().Count());
        for (int i = 0; i < batch.Length; i++)
        {
            Assert.Empty(batch[i].Errors);
            Assert.Equal(!move, File.Exists(batch[i].Spec.Source));
            Assert.Equal($"file-{i}", File.ReadAllText(batch[i].ResultPath!));
        }
        Assert.True(Directory.Exists(At(4)));
        Assert.Equal("original", File.ReadAllText(At(1)));
        Assert.Equal("existing", File.ReadAllText(At(2)));
        Assert.True(File.Exists(At(51)));
        File.Delete(At(3));
        var next = new TransferJob(new(Source("a.txt", "next"), target, move, Conflict.KeepBoth, true, 0));
        TransferJob.PrepareBatch([next]);
        next.Run();
        Assert.Equal(At(3), next.ResultPath);
        Assert.Equal("next", File.ReadAllText(At(3)));
    }

    [Theory]
    [InlineData(".env", ".env (2)")]
    [InlineData(".config.json", ".config (2).json")]
    [InlineData("notes.tar.gz", "notes.tar (2).gz")]
    public void NumberedCopiesKeepTheStemAndFinalExtension(string name, string expected)
    {
        var source = Source(name, "copy");
        var job = new TransferJob(new(source, root.FullName, false, Conflict.KeepBoth, true, 0));
        job.Run();
        Assert.Empty(job.Errors);
        Assert.Equal(Path.Combine(root.FullName, expected), job.ResultPath);
        Assert.Equal("copy", File.ReadAllText(source));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NumberingLongNamesPreservesGraphemeBoundaries(bool move, bool directory)
    {
        var prefix = new string('长', directory ? 250 : 246);
        var extension = directory ? "" : ".txt";
        var name = prefix + "😀abc" + extension;
        Assert.Equal(255, name.Length);
        var target = Output;
        var source = Path.Combine(root.FullName, name);
        if (directory) Directory.CreateDirectory(source);
        File.WriteAllText(directory ? Path.Combine(source, "child") : source, "new");
        File.WriteAllText(Path.Combine(target, name), "old");
        var job = new TransferJob(new(source, target, move, Conflict.KeepBoth, true, 0));
        job.Run();
        Assert.Empty(job.Errors);
        Assert.Equal(Path.Combine(target, prefix + " (2)" + extension), job.ResultPath);
        Assert.Equal("new", File.ReadAllText(directory ? Path.Combine(job.ResultPath!, "child") : job.ResultPath!));
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, name)));
        Assert.Equal(!move, Path.Exists(source));
    }

    [Fact]
    public void NeverTruncateAnExtensionToMakeSpaceForANumber()
    {
        var name = "a." + new string('x', 253);
        var source = Source(name, "keep");
        var existing = Path.Combine(Output, name);
        File.WriteAllText(existing, "old");
        var job = new TransferJob(new(source, Output, false, Conflict.KeepBoth, true, 0));
        job.Run();
        Assert.Single(job.Errors);
        Assert.Null(job.ResultPath);
        Assert.Equal("old", File.ReadAllText(existing));
        Assert.Equal("keep", File.ReadAllText(source));
        Assert.Single(Directory.EnumerateFileSystemEntries(Output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeJournalRequiresTheSamePartialAndPublishesThatFile(bool replace)
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Output;
        string source = Source("large.bin", new string('x', 1024 * 1024));
        var point = ResumePoint.Capture(source);
        var job = new TransferJob(new(source, target, false, Conflict.KeepBoth, true, 1, point)) { State = "运行" };
        var partial = point.Partial(target);
        var work = Task.Run(job.Run);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Interlocked.Read(ref job.Bytes) == 0 && !work.IsCompleted) await Task.Delay(5, timeout.Token);
        job.Cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.True(File.Exists(partial));
        var bytes = File.ReadAllBytes(partial);
        Assert.InRange(bytes.Length, 1, 1024 * 1024 - 1);
        var id = TransferJob.Identity(partial);
        Assert.NotNull(id);
        Assert.Equal(id, job.Spec.Resume!.PartialId);
        var journal = new TransferJournal(Path.Combine(root.FullName, "transfers.json"));
        Assert.Empty(journal.Load());
        await journal.SaveAsync([job]);
        var recovered = Assert.Single(Assert.Single(journal.Load()).RetryJobs());
        Assert.Equal(id, recovered.Spec.Resume!.PartialId);
        if (replace)
        {
            File.Move(partial, partial + ".old");
            File.WriteAllBytes(partial, bytes);
            recovered.Run();
            Assert.Single(recovered.Errors);
            Assert.Null(recovered.ResultPath);
            Assert.Equal(bytes, File.ReadAllBytes(partial));
            Assert.Equal(id, TransferJob.Identity(partial + ".old"));
            Assert.False(File.Exists(Path.Combine(target, "large.bin")));
            return;
        }

        var resume = Task.Run(recovered.Run);
        while (Interlocked.Read(ref recovered.Bytes) <= bytes.Length && !resume.IsCompleted)
            await Task.Delay(5, timeout.Token);
        try
        {
            Assert.ThrowsAny<IOException>(() => File.Move(partial, partial + ".swap"));
            File.WriteAllText(Path.Combine(target, "large.bin"), "late");
        }
        finally { await resume; }
        Assert.Empty(recovered.Errors);
        Assert.Equal(Path.Combine(target, "large (2).bin"), recovered.ResultPath);
        Assert.Equal(id, TransferJob.Identity(recovered.ResultPath!));
        Assert.Equal("late", File.ReadAllText(Path.Combine(target, "large.bin")));
        Assert.False(File.Exists(partial));
        Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(recovered.ResultPath!));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(recovered.ResultPath!));
        recovered.State = "完成";
        using var guard = new PathEdit.CopyGuard(PathEdit.CompletedCopies([recovered])!);
        guard.BeforeDelete(recovered.ResultPath!);
    }

    [Fact]
    public void ResumeHandlesEmptyFilesAndNeverRecreatesAnIdentifiedMissingPartial()
    {
        var source = Source("empty", "");
        var point = ResumePoint.Capture(source);
        var partial = point.Partial(Output);
        File.WriteAllText(partial, "");
        var spec = new TransferSpec(source, Output, false, Conflict.KeepBoth, true, 0,
            point with { PartialId = TransferJob.Identity(partial) });
        File.Move(partial, partial + ".moved");
        var lost = new TransferJob(spec);
        lost.Run();
        Assert.Single(lost.Errors);
        Assert.False(File.Exists(partial));
        Assert.Null(lost.ResultPath);
        var clean = new TransferJob(spec with { Resume = ResumePoint.Capture(source) });
        clean.Run();
        Assert.Empty(clean.Errors);
        Assert.Equal(0, new FileInfo(clean.ResultPath!).Length);
        Assert.True(File.Exists(partial + ".moved"));
    }

    [Fact]
    public void ResumeRejectsRecreatedSourceWithSameLengthAndTimestamp()
    {
        var path = Source("source.txt", "old");
        var point = ResumePoint.Capture(path);
        File.Move(path, path + ".old");
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, new DateTime(point.Modified, DateTimeKind.Utc));
        var job = new TransferJob(new(path, Output, false, Conflict.KeepBoth, true, 0, point));
        job.Run();
        Assert.Single(job.Errors);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Output));
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void LegacyPartialIsReadOnlyEvenWhenItsContentsMatchThePrefix()
    {
        var source = Source("source.txt", "prefix followed by more");
        var captured = ResumePoint.Capture(source);
        var legacy = new ResumePoint(captured.Id, captured.Length, captured.Modified);
        var partial = legacy.Partial(Output);
        File.WriteAllText(partial, "prefix");
        var id = TransferJob.Identity(partial);
        var job = new TransferJob(new(source, Output, false, Conflict.KeepBoth, true, 0, legacy));
        job.Run();
        Assert.Empty(job.Errors);
        Assert.Equal(id, TransferJob.Identity(partial));
        Assert.Equal("prefix", File.ReadAllText(partial));
        Assert.Equal("prefix followed by more", File.ReadAllText(job.ResultPath!));
        Assert.NotEqual(id, TransferJob.Identity(job.ResultPath!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumeLeavesLinkedOrMultiStreamTemporaryFilesUntouched(bool link)
    {
        var source = Source("data.txt", "first second");
        var point = ResumePoint.Capture(source);
        var partial = point.Partial(Output);
        File.WriteAllText(partial, "first");
        point = point with { PartialId = TransferJob.Identity(partial) };
        var other = link ? partial + ".alias" : partial + ":user";
        if (link) Assert.True(CreateHardLinkW(other, partial, 0));
        else File.WriteAllText(other, "stored");
        var job = new TransferJob(new(source, Output, false, Conflict.KeepBoth, true, 0, point));
        job.Run();
        Assert.Single(job.Errors);
        Assert.Null(job.ResultPath);
        Assert.Equal("first", File.ReadAllText(partial));
        Assert.Equal(link ? "first" : "stored", File.ReadAllText(other));
    }

    [Fact]
    public void MovePreservesIdentityAndExistingDestination()
    {
        var source = Source("note.txt", "new");
        var previous = Path.Combine(Output, "note.txt");
        File.WriteAllText(previous, "old");
        var id = FolderUsage.Inspect(source).Id;
        var job = new TransferJob(new(source, Output, true, Conflict.KeepBoth, true, 0));
        job.Run();
        Assert.Empty(job.Errors);
        Assert.False(File.Exists(source));
        Assert.Equal("old", File.ReadAllText(previous));
        Assert.Equal(Path.Combine(Output, "note (2).txt"), job.ResultPath);
        Assert.Equal(id, FolderUsage.Inspect(job.ResultPath!).Id);
    }

    [Fact]
    public void SameFolderMoveAndCancelledMoveLeaveSource()
    {
        var source = Source("stay", "abc");
        var job = new TransferJob(new(source, root.FullName, true, Conflict.KeepBoth, true, 0));
        Assert.Throws<IOException>(job.Run);
        var cancelled = new TransferJob(job.Spec with { Destination = Output });
        cancelled.Cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(cancelled.Run);
        Assert.Equal("abc", File.ReadAllText(source));
        Assert.Empty(Directory.GetFileSystemEntries(Output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkipDoesNotMergeFolders(bool move)
    {
        var folder = root.CreateSubdirectory("folder");
        File.WriteAllText(Path.Combine(folder.FullName, "child"), "x");
        string existing = Directory.CreateDirectory(Path.Combine(Output, folder.Name)).FullName;
        var job = new TransferJob(new(folder.FullName, Output, move, Conflict.Skip, true, 0));
        job.Run();
        Assert.Equal(1, job.Skipped);
        Assert.Single(folder.GetFiles());
        Assert.Empty(Directory.GetFileSystemEntries(existing));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentSameNameJobsKeepEveryItem(bool directory)
    {
        var output = Output;
        var tasks = Enumerable.Range(0, 8).Select(i =>
        {
            var parent = root.CreateSubdirectory(i.ToString());
            var path = Path.Combine(parent.FullName, "item");
            if (directory) Directory.CreateDirectory(path);
            File.WriteAllText(directory ? Path.Combine(path, "value") : path, i.ToString());
            var job = new TransferJob(new(path, output, false, Conflict.KeepBoth, true, 0));
            return Task.Run(() => { job.Run(); Assert.Empty(job.Errors); });
        }).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(Enumerable.Range(0, 8).Select(i => i.ToString()),
            Directory.GetFiles(output, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Order());
    }

    [Fact]
    public void IncompleteCleanupCannotDeleteAReplacementOrHardLink()
    {
        string path = Source(".mika-private.part", "unpublished");
        var id = TransferJob.Identity(path)!;
        File.Move(path, path + ".old");
        File.WriteAllText(path, "new arrival");
        Assert.Throws<IOException>(() => TransferJob.DiscardIncomplete(path, id));
        Assert.Equal("new arrival", File.ReadAllText(path));
        Assert.True(CreateHardLinkW(path + ".alias", path + ".old", 0));
        Assert.Throws<IOException>(() => TransferJob.DiscardIncomplete(path + ".old", id));
        Assert.Equal("unpublished", File.ReadAllText(path + ".old"));
        File.Delete(path + ".alias");
        File.SetAttributes(path + ".old", FileAttributes.ReadOnly);
        try
        {
            TransferJob.DiscardIncomplete(path + ".old", id);
            Assert.False(File.Exists(path + ".old"));
            TransferJob.DiscardIncomplete(path + ".old", id);
        }
        finally { if (File.Exists(path + ".old")) File.SetAttributes(path + ".old", FileAttributes.Normal); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern bool CreateHardLinkW(string link, string source, nint security);

    [Theory]
    [InlineData("")]
    [InlineData("read only file")]
    public void PublishesReadOnlyFilesWithoutChangingTheSource(string content)
    {
        string path = Source("fixed.txt", content);
        var job = new TransferJob(new(path, Output, false, Conflict.KeepBoth, true, 0));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            TransferJob.PrepareBatch([job]);
            job.Copy();
            Assert.Empty(job.Errors);
            Assert.Equal(content, File.ReadAllText(job.ResultPath!));
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            Assert.True(File.GetAttributes(job.ResultPath!).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
            foreach (var file in Directory.GetFiles(Output)) File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Theory]
    [InlineData(Conflict.Skip)]
    [InlineData(Conflict.Ask)]
    [InlineData(Conflict.KeepBoth)]
    public async Task RaceAtPublicationFollowsPolicyAndDiscardsOnlyTheTemporaryFile(Conflict policy)
    {
        var path = Source("late", new string('a', 1024 * 1024));
        string target = Path.Combine(Output, "late");
        var job = new TransferJob(new(path, Output, false, policy, true, 1));
        var work = Task.Run(job.Run);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Interlocked.Read(ref job.Bytes) == 0 && !work.IsCompleted) await Task.Delay(5, timeout.Token);
        File.WriteAllText(target, "new arrival");
        if (policy == Conflict.Ask) await Assert.ThrowsAsync<TransferConflictException>(() => work);
        else await work;
        Assert.Equal("new arrival", File.ReadAllText(target));
        Assert.Empty(job.Errors);
        Assert.Equal(policy == Conflict.Skip ? 1 : 0, job.Skipped);
        Assert.Equal(policy == Conflict.KeepBoth ? 1 : 0, job.Done);
        Assert.Equal(policy == Conflict.KeepBoth ? 2 : 1, Directory.GetFiles(Output).Length);
        Assert.Empty(Directory.GetFiles(Output, ".mika-*"));
    }

    [Fact]
    public async Task CancelDuringCopyLeavesNoPartialOrPublishedFile()
    {
        var path = Source("cancel", new string('a', 2 * 1024 * 1024));
        var job = new TransferJob(new(path, Output, false, Conflict.KeepBoth, true, 1));
        var work = Task.Run(job.Run);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Interlocked.Read(ref job.Bytes) == 0 && !work.IsCompleted) await Task.Delay(5, timeout.Token);
        job.Cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Empty(Directory.GetFiles(Output));
        Assert.Equal(2 * 1024 * 1024, new FileInfo(path).Length);
    }

    [Fact]
    public async Task CrossVolumeMoveNeverDeletesAReplacement()
    {
        if (Path.GetPathRoot(root.FullName) == Path.GetPathRoot(AppContext.BaseDirectory)) return;
        var source = Source("changing", new string('a', 1024 * 1024));
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(source, target.FullName, true, Conflict.KeepBoth, true, 1));
            var run = Task.Run(job.Run);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (Interlocked.Read(ref job.Bytes) == 0 && !run.IsCompleted) await Task.Delay(5, timeout.Token);
                File.Move(source, source + ".original");
                File.WriteAllText(source, "replacement");
            }
            finally { await run; }
            Assert.NotEmpty(job.Errors);
            Assert.Equal("replacement", File.ReadAllText(source));
            Assert.Equal(1024 * 1024, new FileInfo(source + ".original").Length);
        }
        finally { target.Delete(true); }
    }

    [Fact]
    public async Task AddingAStreamDuringCrossVolumeMoveRetainsSource()
    {
        if (Path.GetPathRoot(root.FullName) == Path.GetPathRoot(AppContext.BaseDirectory)) return;
        var source = Source("late-stream", new string('a', 1024 * 1024));
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(source, target.FullName, true, Conflict.KeepBoth, true, 1));
            var transfer = Task.Run(job.Run);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (Interlocked.Read(ref job.Bytes) == 0 && !transfer.IsCompleted) await Task.Delay(5, timeout.Token);
                File.WriteAllText(source + ":late", "user data");
            }
            finally { await transfer; }
            Assert.NotEmpty(job.Errors);
            Assert.Equal("user data", File.ReadAllText(source + ":late"));
            Assert.Equal(1024 * 1024, new FileInfo(source).Length);
            Assert.Empty(target.GetFileSystemInfos());
        }
        finally { target.Delete(true); }
    }

    [Fact]
    public async Task CrossVolumeMoveNeverRemovesNewChildren()
    {
        if (Path.GetPathRoot(root.FullName) == Path.GetPathRoot(AppContext.BaseDirectory)) return;
        var folder = root.CreateSubdirectory("live");
        var original = Path.Combine(folder.FullName, "original");
        File.WriteAllText(original, new string('a', 1024 * 1024));
        var late = Path.Combine(folder.FullName, "new");
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(folder.FullName, target.FullName, true, Conflict.KeepBoth, true, 1));
            var transfer = Task.Run(job.Run);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Interlocked.Read(ref job.Bytes) == 0 && !transfer.IsCompleted) await Task.Delay(5, timeout.Token);
            File.WriteAllText(late, "keep");
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => transfer);
            Assert.Equal("keep", File.ReadAllText(late));
            Assert.False(File.Exists(original));
            Assert.Equal(1024 * 1024, new FileInfo(Path.Combine(target.FullName, "live", "original")).Length);
        }
        finally { target.Delete(true); }
    }

    [Fact]
    public void CrossVolumeDirectoryStreamsFailBeforeMovingChildren()
    {
        if (Path.GetPathRoot(root.FullName) == Path.GetPathRoot(AppContext.BaseDirectory)) return;
        var folder = root.CreateSubdirectory("source");
        var nested = folder.CreateSubdirectory("nested");
        File.WriteAllText(nested.FullName + ":extra", "metadata");
        string file = Path.Combine(folder.FullName, "child");
        File.WriteAllText(file, "payload");
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(folder.FullName, target.FullName, true, Conflict.KeepBoth, true, 0));
            Assert.Throws<IOException>(job.Run);
            Assert.Equal("payload", File.ReadAllText(file));
            Assert.Equal("metadata", File.ReadAllText(nested.FullName + ":extra"));
            Assert.Empty(target.GetFileSystemInfos());
        }
        finally { target.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FolderTransfersPreserveHiddenAttributeAndModifiedTime(bool move)
    {
        var source = root.CreateSubdirectory("hidden");
        var sub = source.CreateSubdirectory("data");
        File.WriteAllText(Path.Combine(sub.FullName, "file"), "test");
        var modified = new DateTime(2021, 4, 5, 12, 0, 0, DateTimeKind.Utc);
        sub.LastWriteTimeUtc = source.LastWriteTimeUtc = modified;
        source.Attributes |= FileAttributes.Hidden;
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(source.FullName, target.FullName, move, Conflict.KeepBoth, true, 0));
            job.Run();
            Assert.Empty(job.Errors);
            var result = Path.Combine(target.FullName, "hidden");
            Assert.True(File.GetAttributes(result).HasFlag(FileAttributes.Hidden));
            Assert.Equal(modified, Directory.GetLastWriteTimeUtc(result));
            Assert.Equal(modified, Directory.GetLastWriteTimeUtc(Path.Combine(result, "data")));
        }
        finally { target.Delete(true); }
    }

    [Fact]
    public void CrossVolumeMovePreservesNamedStreamsAndKeepsLockedFiles()
    {
        if (Path.GetPathRoot(root.FullName) == Path.GetPathRoot(AppContext.BaseDirectory)) return;
        var source = root.CreateSubdirectory("partial");
        var locked = Path.Combine(source.FullName, "locked");
        var tagged = Path.Combine(source.FullName, "tagged");
        File.WriteAllText(locked, "locked");
        File.WriteAllText(tagged, "main");
        File.WriteAllText(tagged + ":metadata", "extra");
        File.WriteAllText(tagged + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3");
        File.WriteAllBytes(tagged + ":empty", []);
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(source.FullName, target.FullName, true, Conflict.KeepBoth, true, 0));
            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None)) job.Run();
            Assert.True(job.Errors.Count == 1, string.Join(Environment.NewLine, job.Errors));
            Assert.False(File.Exists(tagged));
            Assert.Equal(job.Total - "locked".Length, job.Bytes);
            var moved = Assert.Single(Directory.GetFiles(target.FullName, "*", SearchOption.AllDirectories));
            Assert.Equal("main", File.ReadAllText(moved));
            Assert.Equal("extra", File.ReadAllText(moved + ":metadata"));
            Assert.Equal("[ZoneTransfer]\r\nZoneId=3", File.ReadAllText(moved + ":Zone.Identifier"));
            Assert.Empty(File.ReadAllBytes(moved + ":empty"));
            Assert.Equal("locked", File.ReadAllText(locked));
        }
        finally { target.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossVolumeMoveVerifiesBeforeRemovingSource(bool folder)
    {
        var source = Source("cross.txt", "payload");
        if (folder)
        {
            var dir = root.CreateSubdirectory("tree");
            dir.CreateSubdirectory("empty");
            File.Move(source, Path.Combine(dir.FullName, "cross.txt"));
            source = dir.FullName;
        }
        var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var job = new TransferJob(new(source, target.FullName, true, Conflict.KeepBoth, false, 0));
            job.Run();
            Assert.Empty(job.Errors);
            Assert.False(Path.Exists(source));
            var result = folder ? Path.Combine(target.FullName, "tree") : target.FullName;
            Assert.Equal("payload", File.ReadAllText(Path.Combine(result, "cross.txt")));
            if (folder) Assert.True(Directory.Exists(Path.Combine(result, "empty")));
        }
        finally { target.Delete(true); }
    }
}
