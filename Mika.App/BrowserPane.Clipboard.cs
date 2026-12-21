using Mika.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace Mika;

public sealed partial class BrowserPane
{
    sealed record ClipboardSelection(FileDropPackage Package, string[] Paths, string[]? CutIds)
    {
        public bool Move => CutIds != null;
    }

    static ClipboardSelection? clipboard;
    static Task<bool>? publishing;
    static CancellationTokenSource? preparingClipboard;
    static bool preparingCut;
    static HashSet<string>? cutPaths;
    static event Action? CutChanged;
    static EventHandler<object>? clipboardChanged;

    static void SetCutPaths(string[]? paths)
    {
        if (paths == null && cutPaths == null) return;
        cutPaths = paths?.ToHashSet(StringComparer.Ordinal);
        CutChanged?.Invoke();
    }

    void RefreshCutIcons()
    {
        if (Files.ItemsPanelRoot == null) return;
        foreach (var item in Files.ItemsPanelRoot.Children)
            if (item is ListViewItem { ContentTemplateRoot: Grid row }) PaintCutIcon(row);
    }

    static void PaintCutIcon(Grid row)
    {
        double opacity = row.DataContext is Entry entry && cutPaths?.Contains(entry.Path) == true ? .45 : 1;
        if (row.FindName("FileSymbol") is UIElement symbol) symbol.Opacity = opacity;
        if (row.FindName("Thumbnail") is Image image) image.Opacity = opacity;
    }

    // Check ownership on the OLE apartment. Never fetch another application's contents here.
    void WatchClipboard()
    {
        if (clipboardChanged != null) return;
        var queue = DispatcherQueue;
        EventHandler<object> changed = (_, _) => queue.TryEnqueue(() =>
        {
            if (clipboard is { Package.IsCurrent: false }) ReleaseClipboard();
        });
        try
        {
            Clipboard.ContentChanged += changed;
            clipboardChanged = changed;
        }
        catch (COMException error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
    }

    bool CancelCut()
    {
        if (preparingClipboard != null)
        {
            if (!preparingCut) return false;
            preparingClipboard.Cancel();
            return true;
        }
        if (clipboard is not { Move: true } own) return false;
        try
        {
            var sequence = GetClipboardSequenceNumber();
            if (sequence != 0 && own.Package.IsCurrent && sequence == GetClipboardSequenceNumber())
            {
                Clipboard.Clear();
                Model.Status = T("已取消");
            }
            if (!own.Package.IsCurrent) ReleaseClipboard();
        }
        catch (Exception error) { Model.Error = error.Message; }
        return true;
    }

    static async Task<ClipboardSelection> PrepareSelection(Entry[] rows, bool cut, CancellationToken token = default)
    {
        var paths = rows.Select(entry => entry.Path).ToArray();
        var ids = cut ? await Task.Run(() =>
        {
            var result = new string[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                result[i] = TransferJob.Identity(paths[i]) ??
                    throw new IOException(T("无法核对文件标识，请改用保留两份的复制方式。"));
            }
            return result;
        }, token) : null;
        return new(await FileDropPackage.CreateAsync(paths, cut, token), paths, ids);
    }

    internal static void ReleaseClipboard()
    {
        var previous = clipboard;
        clipboard = null;
        if (previous == null) return;
        SetCutPaths(null);
        if (clipboardChanged != null)
        {
            try { Clipboard.ContentChanged -= clipboardChanged; }
            catch (COMException error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
            clipboardChanged = null;
        }
        try { previous.Package.Flush(); }
        catch (COMException error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
        finally { previous.Package.Dispose(); }
    }

    static CancellationTokenSource BeginClipboardRequest(bool cut)
    {
        preparingClipboard?.Cancel();
        preparingCut = cut;
        return preparingClipboard = new CancellationTokenSource();
    }

    async Task CopySelection(Entry[] rows, bool cut)
    {
        if (rows.Length == 0) return;
        using var request = BeginClipboardRequest(cut);
        var write = publishing = WriteClipboard(rows, cut, request.Token);
        try { await write; }
        finally
        {
            if (publishing == write)
            {
                publishing = null;
                preparingClipboard = null;
            }
        }
    }

    async Task<bool> WriteClipboard(Entry[] rows, bool cut, CancellationToken token)
    {
        var sequence = GetClipboardSequenceNumber();
        string location = Model.Current;
        ClipboardSelection? prepared = null;
        try
        {
            prepared = await PrepareSelection(rows, cut, token);
            token.ThrowIfCancellationRequested();
            if (sequence == 0 || sequence != GetClipboardSequenceNumber())
            {
                if (Model.Current == location) Model.Status = T("剪贴板已更新，未替换内容。");
                return false;
            }
            prepared.Package.Publish();
            clipboard?.Package.Dispose();
            clipboard = prepared;
            prepared = null;
            WatchClipboard();
            SetCutPaths(cut ? clipboard.Paths : null);
            if (Model.Current == location)
                Model.Status = T(cut ? "已剪切" : "已复制") + " · " + F("{0} 项", rows.Length);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception error) { if (!token.IsCancellationRequested) Model.Error = error.Message; return false; }
        finally { prepared?.Package.Dispose(); }
    }

    Task<bool> PasteSelection(ClipboardSelection selection, string target) =>
        Schedule(selection.Paths, target, selection.Move, selection.CutIds);

    async Task PasteFiles(string target)
    {
        try
        {
            if (publishing is { } write && !await write) return;
            var sequence = GetClipboardSequenceNumber();
            if (clipboard is { } own)
            {
                if (own.Package.IsCurrent)
                {
                    if (await PasteSelection(own, target) && own.Move &&
                        preparingClipboard == null && own == clipboard && own.Package.IsCurrent && sequence != 0 && sequence == GetClipboardSequenceNumber())
                    {
                        Clipboard.Clear();
                        ReleaseClipboard();
                    }
                    return;
                }
                ReleaseClipboard();
            }
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.StorageItems)) throw new IOException(T("剪贴板中没有文件。"));
            var operation = view.RequestedOperation == DataPackageOperation.Move ? DataPackageOperation.Move : DataPackageOperation.Copy;
            if (await Transfer(view, target, operation) && operation == DataPackageOperation.Move && preparingClipboard == null &&
                sequence != 0 && sequence == GetClipboardSequenceNumber())
            {
                view.ReportOperationCompleted(operation);
                if (sequence == GetClipboardSequenceNumber()) Clipboard.Clear();
            }
        }
        catch (Exception error) { Model.Error = error.Message; }
    }
}
