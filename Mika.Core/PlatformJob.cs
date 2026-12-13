namespace Mika.Core;

public sealed class PlatformJob(string name)
{
    static readonly AsyncLocal<PlatformJob?> Current = new();
    static readonly object Gate = new();
    static readonly List<PlatformJob> Waiting = [];
    static PlatformJob? active;
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ManualResetEventSlim running = new(true);
    readonly CancellationTokenSource stop = new();
    long steps;

    public string Name => name;
    public long Steps => Interlocked.Read(ref steps);
    public bool Paused => !running.IsSet;
    public bool Active { get { lock (Gate) return active == this; } }
    internal CancellationToken StopToken => stop.Token;
    public static PlatformJob[] All
    {
        get { lock (Gate) return active == null ? Waiting.ToArray() : [active,..Waiting]; }
    }

    public void Pause(bool pause)
    {
        lock (Gate)
        {
            if (active != this) return;
            if (pause) running.Reset(); else running.Set();
        }
    }
    public void Cancel() => stop.Cancel();
    public void Prioritize()
    {
        lock (Gate) if (Waiting.Remove(this)) Waiting.Insert(0,this);
    }
    static void Dispatch()
    {
        if (active != null || Waiting.Count == 0) return;
        active = Waiting[0];
        Waiting.RemoveAt(0);
        active.ready.TrySetResult();
    }
    internal Task Enter(CancellationToken token)
    {
        lock (Gate)
        {
            Waiting.Add(this);
            Dispatch();
        }
        return ready.Task.WaitAsync(token);
    }
    internal void Leave()
    {
        lock (Gate)
        {
            if (active == this) active = null;
            else Waiting.Remove(this);
            Dispatch();
        }
    }
    internal T Invoke<T>(Func<CancellationToken,T> work,CancellationToken token)
    {
        Current.Value = this;
        try { Checkpoint(token); return work(token); }
        finally { Current.Value = null; }
    }
    internal static void Checkpoint(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Current.Value is not { } job) return;
        job.running.Wait(token);
        Interlocked.Increment(ref job.steps);
    }
}
