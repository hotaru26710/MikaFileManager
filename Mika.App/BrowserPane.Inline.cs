using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Mika.Core;
using Windows.System;

namespace Mika;

public sealed partial class BrowserPane
{
    enum InlineMode { None, NewFolder, Rename, Create }

    InlineMode inlineMode;
    Entry? inlineEntry;
    string inlineOriginal = "";
    TaskCompletionSource<string?>? inlineCreateResult;
    bool inlineBusy;
    ScrollViewer? inlineScroller;

    int inlineVersion;
    Task<(BatchRename? Selection, string? Error)>? inlineCapture;

    // Capture once per editor. Editing the name, or retrying after a collision,
    // must not authorize another item that takes over the original path.
    static (BatchRename?, string?) CaptureRename(Entry item)
    {
        try { return (BatchRename.Capture([item]), null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    internal void BeginNewFolder()
    {
        if (InUse || Model.InBin || Model.InComputer || Model.Searching || Model.Current.Length == 0) return;
        var scroller = FindDescendant<ScrollViewer>(Files);
        scroller?.ChangeView(null, 0, null, true);
        ShowInline(InlineMode.NewFolder, null, "", T("新建文件夹"), "\uE710");
    }

    internal void BeginRename(Entry entry, bool retried = false)
    {
        if (InUse || Model.InBin || Model.InComputer || Model.Current.Length == 0) return;
        if (Files.ContainerFromItem(entry) is not ListViewItem)
        {
            Files.ScrollIntoView(entry);
            Files.UpdateLayout();
            if (Files.ContainerFromItem(entry) is not ListViewItem)
            {
                if (!retried) DispatcherQueue.TryEnqueue(() =>
                {
                    if (inlineMode == InlineMode.None && Model.Entries.Contains(entry)) BeginRename(entry, true);
                });
                return;
            }
        }
        ShowInline(InlineMode.Rename, entry, entry.Name, T("名称"));
    }

    internal Task<string?> PromptCreate(string glyph, string suggestion)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (InUse || Model.InBin || Model.InComputer || Model.Searching || Model.Current.Length == 0)
        {
            completion.SetResult(null);
            return completion.Task;
        }
        inlineCreateResult = completion;
        ShowInline(InlineMode.Create, null, suggestion, T("名称"), glyph);
        return completion.Task;
    }

    void ShowInline(InlineMode mode, Entry? entry, string text, string placeholder, string glyph = "\uE710")
    {
        inlineVersion++;
        inlineMode = mode;
        inlineCapture = mode == InlineMode.Rename ? Task.Run(() => CaptureRename(entry!)) : null;
        inlineEntry = entry;
        inlineOriginal = text;
        inlineBusy = false;
        InlineIcon.Item = entry;
        InlineIcon.Visibility = Show(entry != null);
        InlineCreateGlyph.Visibility = Show(entry == null);
        InlineCreateGlyph.Glyph = glyph;
        InlineEditor.IsEnabled = true;
        InlineEditor.PlaceholderText = placeholder;
        InlineEditor.Text = text;
        InlineError.Text = "";
        InlineError.Visibility = Visibility.Collapsed;
        InlineRow.Visibility = Visibility.Visible;
        ListSurface.SizeChanged -= InlineAreaChanged;
        ListSurface.SizeChanged += InlineAreaChanged;
        inlineScroller = FindDescendant<ScrollViewer>(Files);
        if (inlineScroller != null) inlineScroller.ViewChanged += InlineScrolled;
        UpdateState();
        PlaceInline();
        InlineEditor.Focus(FocusState.Programmatic);
        if (mode == InlineMode.Create)
        {
            int length = Path.GetFileNameWithoutExtension(text).Length;
            InlineEditor.Select(0, length > 0 ? length : text.Length);
        }
        else if (mode == InlineMode.Rename)
        {
            int length = entry!.Folder ? text.Length : Path.GetFileNameWithoutExtension(text).Length;
            InlineEditor.Select(0, length > 0 ? length : text.Length);
        }
        else InlineEditor.SelectAll();
    }

    void PlaceInline()
    {
        if (inlineMode == InlineMode.None) return;
        double left = 8, top = 0;
        double width = Math.Max(120, ListSurface.ActualWidth - 16);
        bool tile = inlineEntry != null && viewMode != 0;
        if (inlineEntry != null && Files.ContainerFromItem(inlineEntry) is ListViewItem box && box.ActualHeight > 0)
        {
            var point = box.TransformToVisual(ListSurface).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (tile)
            {
                left = Math.Max(4, point.X + 8);
                top = Math.Max(0, point.Y + box.ActualHeight - 46);
                width = Math.Max(120, box.ActualWidth - 16);
            }
            else top = Math.Max(0, point.Y);
        }
        InlineRow.HorizontalAlignment = HorizontalAlignment.Left;
        InlineRow.VerticalAlignment = VerticalAlignment.Top;
        InlineRow.Width = width;
        InlineRow.Margin = new Thickness(left, top, 0, 0);
        InlineIconHost.Visibility = Show(inlineEntry == null || !tile);
    }

    void InlineAreaChanged(object sender, SizeChangedEventArgs args) => PlaceInline();

    void InlineScrolled(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (inlineMode == InlineMode.None) return;
        if (inlineEntry == null) return;
        if (inlineBusy) return;
        if (Files.ContainerFromItem(inlineEntry) is ListViewItem box && box.ActualHeight > 0) PlaceInline();
        else CancelInline();
    }

    void InlineTextChanged(object sender, TextChangedEventArgs args)
    {
        if (InlineError.Visibility == Visibility.Visible && !inlineBusy)
        {
            InlineError.Text = "";
            InlineError.Visibility = Visibility.Collapsed;
        }
    }

    async void InlineKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        if (e.Key == VirtualKey.Escape) CancelInline();
        else await CommitInline();
    }

    async void InlineBlur(object sender, RoutedEventArgs e)
    {
        if (inlineMode == InlineMode.None || inlineBusy) return;
        if (inlineMode == InlineMode.Rename && InlineEditor.Text == inlineOriginal) { CancelInline(); return; }
        if (string.IsNullOrWhiteSpace(InlineEditor.Text)) { CancelInline(); return; }
        await CommitInline(cancelOnInvalid: true);
    }

    async Task<string?> InlineNameError(string raw, InlineMode mode, Entry? entry)
    {
        if (string.IsNullOrWhiteSpace(raw)) return T("名称不能为空");
        if (raw.Length > 255) return T("名称不能超过 255 个字符。");
        if (!LocalFiles.ValidName(raw)) return T("名称无效");
        var directory = entry?.Location ?? Model.Current;
        if (directory.Length == 0) return T("当前目录不可用");
        var target = Path.Combine(directory, raw);
        if (mode == InlineMode.Rename && target.Equals(entry!.Path, StringComparison.OrdinalIgnoreCase)) return null;
        return await Task.Run(() => Path.Exists(target)) ? T("名称已存在") : null;
    }

    void ShowInlineError(string message)
    {
        inlineBusy = false;
        InlineEditor.IsEnabled = true;
        InlineError.Text = message;
        InlineError.Visibility = Visibility.Visible;
        InlineEditor.Focus(FocusState.Programmatic);
        InlineEditor.SelectAll();
    }

    async Task CommitInline(bool cancelOnInvalid = false)
    {
        if (inlineMode == InlineMode.None || inlineBusy) return;
        var mode = inlineMode;
        var entry = inlineEntry;
        var raw = InlineEditor.Text;
        if (mode == InlineMode.Rename && raw == inlineOriginal)
        {
            CancelInline();
            return;
        }
        int version = inlineVersion;
        inlineBusy = true;
        InlineEditor.IsEnabled = false;
        InlineError.Visibility = Visibility.Collapsed;
        var error = await InlineNameError(raw, mode, entry);
        if (version != inlineVersion) return;
        if (error != null)
        {
            if (cancelOnInvalid) CancelInline();
            else ShowInlineError(error);
            return;
        }
        if (mode == InlineMode.Create)
        {
            var completion = inlineCreateResult;
            inlineCreateResult = null;
            EndInline();
            if (tabActive) FocusList();
            completion?.TrySetResult(raw);
            return;
        }
        string? newPath = null;
        if (mode == InlineMode.NewFolder)
        {
            var directory = Model.Current;
            bool ok = await Model.ModifyAsync(() => Task.Run(() => LocalFiles.CreateFolder(directory, raw)));
            if (version != inlineVersion) return;
            if (!ok)
            {
                ShowInlineError(Model.Error.Length > 0 ? Model.Error : T("无法创建文件夹"));
                return;
            }
            newPath = Path.Combine(directory, raw);
        }
        else
        {
            var captured = await inlineCapture!;
            if (version != inlineVersion) return;
            if (captured.Selection == null)
            {
                ShowInlineError(captured.Error ?? T("无法重命名"));
                return;
            }
            bool renamed = false;
            bool ok = await Model.ModifyAsync(async () =>
            {
                var result = await ShellFiles.RenameAsync(captured.Selection, raw);
                renamed = result.Completed > 0;
                if (renamed) Record(T("重命名"), result.History);
                if (result.Error != null) throw result.Error;
            });
            if (version != inlineVersion) return;
            if (!ok && !renamed)
            {
                if (Model.Entries.FirstOrDefault(e => e.Path.Equals(entry!.Path, StringComparison.OrdinalIgnoreCase)) is { } refreshed)
                {
                    inlineEntry = refreshed;
                    InlineIcon.Item = refreshed;
                    PlaceInline();
                }
                ShowInlineError(Model.Error.Length > 0 ? Model.Error : T("无法重命名"));
                return;
            }
            newPath = Path.Combine(entry!.Location, raw);
        }
        EndInline();
        if (newPath != null) SelectPath(newPath);
        if (tabActive) FocusList();
    }

    void CancelInline()
    {
        if (inlineMode == InlineMode.None) return;
        var completion = inlineCreateResult;
        inlineCreateResult = null;
        EndInline();
        completion?.TrySetResult(null);
        if (tabActive) FocusList();
    }

    void EndInline()
    {
        inlineVersion++;
        inlineMode = InlineMode.None;
        inlineCapture = null;
        inlineEntry = null;
        inlineOriginal = "";
        inlineBusy = false;
        InlineRow.Visibility = Visibility.Collapsed;
        InlineEditor.IsEnabled = true;
        InlineError.Text = "";
        InlineError.Visibility = Visibility.Collapsed;
        ListSurface.SizeChanged -= InlineAreaChanged;
        if (inlineScroller != null) inlineScroller.ViewChanged -= InlineScrolled;
        inlineScroller = null;
        UpdateState();
    }
}
