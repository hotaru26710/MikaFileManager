using System.Runtime.InteropServices;

namespace Mika.Core;

// The Windows SDK declares these slots in IFileOperationProgressSink order.
// Item pointers belong to Shell and are valid only during the callback.
[ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
    [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint created);
    [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created);
    [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created);
    [PreserveSig] int PreDeleteItem(uint flags, nint item);
    [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint created);
    [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
    [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created);
    [PreserveSig] int UpdateProgress(uint total, uint completed);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class DeleteGuard(bool recycle, IProgress<int>? progress = null, Action<nint>? check = null,
    Action<nint>? recycled = null) : IFileOperationProgressSink
{
    long lastProgress;
    internal bool Refused { get; private set; }
    internal Exception? Rejection { get; private set; }
    internal int Completed { get; private set; }
    internal int Failure { get; private set; }

    public int PreDeleteItem(uint flags, nint item)
    {
        const uint recycleIfPossible = 0x80;
        if (recycle && (flags & recycleIfPossible) == 0) Refused = true;
        else if (!Refused && Rejection == null)
        {
            try { check?.Invoke(item); return 0; }
            catch (Exception error) { Rejection = error; }
        }
        return unchecked((int)0x80004004); // E_ABORT, never approve a permanent fallback.
    }

    public int PostDeleteItem(uint flags, nint item, int result, nint created)
    {
        if (result < 0) Failure = result;
        else if (!recycle || created != 0)
        {
            Completed++;
            if (recycle && recycled != null)
            {
                // The returned Recycle Bin item is valid only during this callback.
                // Failure to identify it disables partial undo, not the file operation.
                try { recycled(created); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning(error.Message); }
            }
            long now = Environment.TickCount64;
            if (now - lastProgress >= 100)
            {
                progress?.Report(Completed);
                lastProgress = now;
            }
        }
        return 0;
    }

    public int StartOperations() => 0;
    public int FinishOperations(int result) => 0;
    public int PreRenameItem(uint flags, nint item, nint name) => 0;
    public int PostRenameItem(uint flags, nint item, nint name, int result, nint created) => 0;
    public int PreMoveItem(uint flags, nint item, nint folder, nint name) => 0;
    public int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created) => 0;
    public int PreCopyItem(uint flags, nint item, nint folder, nint name) => 0;
    public int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created) => 0;
    public int PreNewItem(uint flags, nint folder, nint name) => 0;
    public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created) => 0;
    public int UpdateProgress(uint total, uint completed) => 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}
