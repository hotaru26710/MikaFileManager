using Mika.Core;

namespace Mika.Tests;

public sealed class NavigationCancellationTests : IDisposable
{
    readonly Browser model = new(new());
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mika-cancel-navigation-");
    public void Dispose() => root.Delete(true);

    async Task<string> Populate()
    {
        File.WriteAllText(Path.Combine(root.FullName, "file.txt"), "record");
        var target = root.CreateSubdirectory("child").FullName;
        await model.Navigate(root.FullName);
        model.Filter = "file";
        await model.GroupAsync("Kind");
        return target;
    }

    [Fact]
    public async Task CanceledRestoreDoesNotChangeRowsPositionsHistoryOrSettings()
    {
        var target = await Populate();
        var original = model.Entries;
        var status = model.Status;
        int captures = 0;
        model.CapturePosition = _ => { captures++; return null; };
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.Status) && model.Reading) model.CancelNavigation();
        };
        var next = new NavigationState(target, [target], [root.FullName], true)
        {
            GroupColumn = "Date", SortColumn = "Size", ShowHidden = false, Descending = true
        };
        Assert.False(await model.Restore(next));
        Assert.False(await model.SetHiddenAsync(false));
        Assert.Equal(0, captures);
        Assert.False(model.Busy || model.Reading || model.CanBack || model.CanForward);
        Assert.True(model.ShowHidden);
        Assert.Equal("Kind", model.GroupColumn);
        Assert.Equal("Name", model.SortColumn);
        Assert.Equal("file", model.Filter);
        Assert.Equal(root.FullName, model.Address);
        Assert.Equal(root.FullName, model.Current);
        Assert.Equal(status, model.Status);
        Assert.Empty(model.Error);
        Assert.Same(original, model.Entries);
        Assert.False(model.CancelNavigation());
    }

    [Fact]
    public async Task SupersedingBackBeforeEnumerationDoesNotPopTheWrongVisit()
    {
        var child = await Populate();
        var other = root.CreateSubdirectory("other").FullName;
        await model.Navigate(child);
        Task? navigation = null;
        bool replace = true;
        model.PropertyChanged += (_, args) =>
        {
            if (replace && args.PropertyName == nameof(model.Status) && model.Reading)
            {
                replace = false;
                navigation = model.Navigate(other);
            }
        };
        await model.BackCommand.ExecuteAsync(null);
        Assert.NotNull(navigation);
        await navigation;
        Assert.Equal(other, model.Current);
        Assert.Equal(new[] { child, root.FullName }, model.Snapshot().Back);
        Assert.False(model.CanForward || model.Reading || model.Busy);
        await model.JumpHistory(true, 1, root.FullName);
        Assert.Equal("file", model.Filter);
        Assert.Equal(new[] { child, other }, model.Snapshot().Forward);
    }

    [Fact]
    public async Task CancelReturnsWhileBlockedProviderStillOwnsItsSlot()
    {
        var target = await Populate();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        var blocked = model.ReadLocation(async token =>
        {
            await Browser.ReadInBackground<int>(@"\\server\share", () =>
            {
                entered.SetResult();
                try { gate.Wait(TimeSpan.FromSeconds(15)); throw new IOException("late failure"); }
                finally { finished.SetResult(); }
            }, token);
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.Reading && model.Busy);
            Assert.True(model.CancelNavigation());
            Assert.True(model.Idle);
            Assert.False(await blocked.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(finished.Task.IsCompleted);
            await model.Navigate(target);
            Assert.Equal(target, model.Current);
        }
        finally
        {
            gate.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Empty(model.Error);
        Assert.Equal(new[] { root.FullName }, model.Snapshot().Back);
    }

    [Fact]
    public async Task ANewRequestOwnsBusyAndErrorsWhenTheOldRequestEndsLate()
    {
        var target = await Populate();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = model.ReadLocation(async token =>
        {
            await gate.Task;
            token.ThrowIfCancellationRequested();
        });
        var latest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = model.ReadLocation(_ => latest.Task);
        gate.SetResult();
        Assert.False(await old);
        Assert.True(model.Reading && model.Busy);
        Assert.Empty(model.Error);
        latest.SetException(new IOException("new failure"));
        Assert.False(await current);
        Assert.True(model.Idle);
        Assert.Equal("new failure", model.Error);
        await model.Navigate(target);
        Assert.Empty(model.Error);
    }

    [Fact]
    public async Task AWriteAndItsRefreshCannotBeCanceledOrReplacedByNavigation()
    {
        var target = await Populate();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = model.ModifyAsync(() => finish.Task);
        try
        {
            Assert.True(model.Busy);
            Assert.False(model.Reading);
            Assert.False(model.CancelNavigation());
            await model.Navigate(target);
            Assert.Equal(root.FullName, model.Current);
        }
        finally { finish.TrySetResult(); }
        Assert.True(await change);
        Assert.Equal(root.FullName, model.Current);
        Assert.True(model.Idle);
    }

    [Fact]
    public async Task CancelBeforeFirstFolderLeavesAUsableLocation()
    {
        var target = root.CreateSubdirectory("first");
        bool once = true;
        model.PropertyChanged += (_, args) =>
        {
            if (once && args.PropertyName == nameof(model.Busy) && model.Busy)
            {
                once = false;
                model.CancelNavigation();
            }
        };
        await model.Navigate(target.FullName);
        Assert.True(model.InComputer);
        Assert.True(model.Idle);
        Assert.False(model.CanBack);
        Assert.Empty(model.Error);
        await model.Navigate(target.FullName);
        Assert.Equal(target.FullName, model.Current);
    }
}
