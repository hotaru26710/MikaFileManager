using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mika.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    // Shared by all panes and windows in this process. Only keep metadata for the current session.
    sealed record HistoryItem(string Label, PathEdit Edit);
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
        if (edit == null) return;
        history.Add(new(label, edit));
        if (history.Count > 40) history.RemoveAt(0);
        historyCursor = history.Count;
    }

    async Task TrackEdit(string label, (string Before, string After)[] paths, Func<Task> operation)
    {
        var edit = await Task.Run(() => PathEdit.Capture(paths));
        await operation();
        Record(label, edit != null && await Task.Run(edit.WasApplied) ? edit : null);
    }

    async Task TrackDeletion(string[] paths, Func<Task> operation)
    {
        var edit = await Task.Run(() => PathEdit.CaptureDeletion(paths));
        await operation();
        Record(T("删除"), edit != null && await Task.Run(edit.WasApplied) ? edit : null);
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
            var content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = (edit.Count == 1 ? "" : F("共 {0} 项，首项如下", edit.Count) + "\n\n") +
                    (edit.IsDeletion ? F("从回收站还原到 {0}", edit.Target(false)) : $"{edit.Source(redo)}\n→ {edit.Target(redo)}") +
                    "\n\n" + T("遇到冲突时停止，不覆盖已有项目。")
            };
            if (!await Confirm(verb + " · " + item.Label, content, verb)) return;
            if (PendingEdit(redo) != item) throw new IOException(T("操作历史已变化，请重新选择。"));
            bool applied = await Model.ModifyAsync(async () =>
            {
                if (edit.IsDeletion)
                {
                    var bin = await ShellFiles.ReadBinAsync();
                    var rows = await Task.Run(() => edit.MatchRecycled(bin));
                    await ShellFiles.RestoreAsync(rows, null);
                }
                else await Task.Run(() => edit.Replay(redo));
                if (PendingEdit(redo) == item)
                {
                    historyCursor += redo ? 1 : -1;
                    if (edit.IsDeletion) history.RemoveAt(historyCursor);
                }
                else history.Clear();
                historyCursor = Math.Min(historyCursor, history.Count);
            });
            if (!applied) return;
            SelectPath(edit.Target(redo));
            Model.Status = F("已{0}{1} · {2} 项", verb, item.Label, edit.Count);
        }
        catch (Exception error) { Model.Error = error.Message; }
        finally { interacting = replaying = false; }
    }
}
