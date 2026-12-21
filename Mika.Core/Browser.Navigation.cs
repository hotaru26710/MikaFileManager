using System.Diagnostics;
using static Mika.Core.UiText;

namespace Mika.Core;

public partial class Browser
{
    // A blocked network provider may ignore cancellation inside one OS call.
    // Bound detached work and leave local drives their own slots.
    static readonly SemaphoreSlim localReads = new(4), networkReads = new(2);
    sealed class ListingRequest(string previousStatus) : IDisposable
    {
        public readonly string PreviousStatus = previousStatus;
        public readonly CancellationTokenSource Source = new();
        public void Dispose() => Source.Dispose();
    }

    ListingRequest? reading;
    public bool Reading => reading != null;

    public bool CancelNavigation()
    {
        if (reading is not { } request) return false;
        reading = null;
        request.Source.Cancel();
        Address = Current;
        Status = request.PreviousStatus;
        Busy = false;
        if (Current.Length == 0) _ = Navigate(Computer);
        return true;
    }

    // Reads may supersede each other. RunAsync still protects edits, sorts and
    // other operations that must finish before changing location.
    internal async Task<bool> ReadLocation(Func<CancellationToken, Task> action)
    {
        if (Busy && reading == null) return false;
        var previous = reading;
        using var request = new ListingRequest(previous?.PreviousStatus ?? Status);
        reading = request;
        previous?.Source.Cancel();
        var token = request.Source.Token;
        try
        {
            Error = "";
            Busy = true;
            token.ThrowIfCancellationRequested();
            await action(token);
            return reading == request;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception ex) when (token.IsCancellationRequested)
        {
            Trace.TraceInformation("Superseded listing ended with {0}", ex.GetType().Name);
            return false;
        }
        catch (Exception ex)
        {
            Address = Current;
            Status = Error = ex.Message;
            return false;
        }
        finally
        {
            if (reading == request)
            {
                reading = null;
                Busy = false;
            }
        }
    }

    internal static async Task<T> ReadInBackground<T>(string path, Func<T> work, CancellationToken token)
    {
        if (!token.CanBeCanceled) return await Task.Run(work).ConfigureAwait(false);
        var slots = path.StartsWith(@"\\", StringComparison.Ordinal) ? networkReads : localReads;
        await slots.WaitAsync(token).ConfigureAwait(false);
        // The worker owns its slot even if the caller stopped waiting.
        var task = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return work();
            }
            finally { slots.Release(); }
        });
        return await AwaitRead(task, token).ConfigureAwait(false);
    }

    static async Task<T> AwaitRead<T>(Task<T> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = task.ContinueWith(static failed =>
                Trace.TraceInformation("Canceled listing ended with {0}", failed.Exception!.GetBaseException().GetType().Name),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }
}
