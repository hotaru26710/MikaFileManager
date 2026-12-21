using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    // Shared by all panes and windows in this process. Only keep metadata for the current session.
    sealed record HistoryItem(string Label, PathEdit Edit);
    const int HistoryLimit = 40;
    static readonly List<HistoryItem> history = [];
    static int historyCursor;
    static bool replaying;

    static HistoryItem? PendingEdit(bool redo)
    {
        var index = redo ? historyCursor : historyCursor - 1;
        return index >= 0 && index < history.Count ? history[index] : null;
    }

    static void Record(string label, PathEdit? edit)
    {
        if (historyCursor < history.Count) history.RemoveRange(historyCursor, history.Count - historyCursor);
        if (edit == null)
        {
            // Ctrl+Z must not jump past a completed but untracked change.
            history.Clear();
            historyCursor = 0;
            return;
        }
        history.Add(new(label, edit));
        if (history.Count > HistoryLimit) history.RemoveAt(0);
        historyCursor = history.Count;
    }

    internal event Action<string, Func<Task>>? UndoOffered;

    static async Task<PathEdit?> RecordDeletion(DeletionPlan plan)
    {
        if (plan.Completed == 0) return null;
        var edit = await Task.Run(() =>
        {
            var completed = plan.CompletedHistory();
            return completed?.WasApplied() == true ? completed : null;
        });
        Record(T("删除"), edit);
        return edit;
    }

    void OfferUndo(PathEdit edit, string message)
    {
        UndoOffered?.Invoke(message, async () =>
        {
            if (PendingEdit(false)?.Edit != edit || !IsLoaded || InUse || replaying)
            {
                Model.Error = T("操作历史已变化，请重新选择。");
                return;
            }
            await ReplayEdit(false);
        });
    }

    CancellationTokenSource? copyCheck;

    bool StopEdit()
    {
        var operation = copyCheck ?? renaming ?? preparingDeletion;
        if (operation == null) return false;
        operation.Cancel();
        UpdateNavigation();
        return true;
    }

    static void SplitCopyUndo(HistoryItem item, PartialCopyUndoException error)
    {
        // Ctrl+Z can retry the untouched part. Ctrl+Y only restores
        // the copies known to have reached the Recycle Bin.
        history[historyCursor - 1] = new(item.Label, error.Remaining);
        history.Insert(historyCursor, new(item.Label, error.Removed));
        if (history.Count > HistoryLimit)
        {
            if (historyCursor == 1) history.RemoveAt(history.Count - 1);
            else { history.RemoveAt(0); historyCursor--; }
        }
    }

    async Task ReplayEdit(bool redo)
    {
        if (InUse || replaying) return;
        var verb = redo ? T("重做") : T("撤销");
        var item = PendingEdit(redo);
        if (item == null) { Model.Status = F("没有可{0}的操作", verb); return; }
        interacting = replaying = true;
        try
        {
            var edit = item.Edit;
            if (edit.IsCopy && !redo && preferences.ConfirmRecycle)
            {
                string names = string.Join("\n", edit.CopyTargets.Take(3));
                if (edit.Count > 3) names += "\n…";
                if (!await Confirm(F("将 {0} 项移入回收站？", edit.Count),
                    new TextBlock { Text = names, TextWrapping = TextWrapping.Wrap }, T("撤销"))) return;
            }
            if (PendingEdit(redo) != item) throw new IOException(T("操作历史已变化，请重新选择。"));
            using var check = edit.IsCopy && !redo ? new CancellationTokenSource() : null;
            string? warning = null;
            bool applied = await Model.ModifyAsync(async () =>
            {
                PathEdit? restored = null;
                if (edit.IsDeletion || edit.IsCopy && redo)
                {
                    var bin = await ShellFiles.ReadBinAsync();
                    var rows = await Task.Run(() => edit.MatchRecycled(bin));
                    await ShellFiles.RestoreAsync(rows, null);
                    if (edit.IsCopy) restored = await Task.Run(edit.RestoredCopies);
                }
                else if (edit.IsCopy)
                {
                    var progress = new Progress<int>(count =>
                    {
                        if (replaying && PendingEdit(false) == item)
                            Model.Status = F("正在删除 {0} / {1} 项", Math.Min(count, edit.Count), edit.Count);
                    });
                    copyCheck = check!;
                    UpdateNavigation();
                    Model.Status = F("正在核对副本 · {0}%", 0);
                    var verification = new Progress<int>(percent =>
                    {
                        if (copyCheck == check && !check!.IsCancellationRequested)
                            Model.Status = F("正在核对副本 · {0}%", percent);
                    });
                    try
                    {
                        await edit.UndoCopyAsync(ownerHandle, progress, verification, check!.Token, () =>
                        {
                            copyCheck = null;
                            UpdateNavigation();
                            if (PendingEdit(false) != item) throw new IOException(T("操作历史已变化，请重新选择。"));
                            Model.Status = F("正在删除 {0} / {1} 项", 0, edit.Count);
                        });
                    }
                    catch (PartialCopyUndoException error) when (PendingEdit(false) == item)
                    {
                        SplitCopyUndo(item, error);
                        throw new IOException(F("{0} 按 Ctrl+Y 恢复已回收的副本。", error.Message), error);
                    }
                    catch (DeletionHistoryException error) { warning = error.Message; }
                }
                else await Task.Run(() => edit.Replay(redo));
                if (PendingEdit(redo) == item)
                {
                    historyCursor += redo ? 1 : -1;
                    if (edit.IsDeletion) history.RemoveAt(historyCursor);
                    else if (edit.IsCopy && redo)
                    {
                        if (restored != null) history[historyCursor - 1] = new(item.Label, restored);
                        else history.Clear();
                    }
                }
                else history.Clear();
                historyCursor = Math.Min(historyCursor, history.Count);
            }, check?.Token ?? default);
            if (!applied) return;
            if (!edit.IsCopy || redo)
            {
                if (edit.Count == 1) SelectPath(edit.Target(redo));
                else RestoreListing(new(null, edit.Targets(redo).ToHashSet(StringComparer.Ordinal)));
            }
            Model.Status = F("已{0} · {1}", verb, item.Label);
            if (warning != null) Model.Error = warning;
        }
        catch (Exception error) { Model.Error = error.Message; }
        finally
        {
            if (copyCheck != null)
            {
                copyCheck = null;
                UpdateNavigation();
            }
            interacting = replaying = false;
        }
    }
}
