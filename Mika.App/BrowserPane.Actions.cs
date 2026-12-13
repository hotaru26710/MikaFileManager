using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Mika.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    enum ActionId { Cut, Copy, Paste, Rename, Delete, All }

    static readonly (ActionId Id, string Label, string Shortcut, string Icon)[] Commands =
    [
        (ActionId.Cut, "剪切", "Ctrl+X", "\uE8C6"),
        (ActionId.Copy, "复制", "Ctrl+C", "\uE8C8"),
        (ActionId.Paste, "粘贴", "Ctrl+V", "\uE77F"),
        (ActionId.Rename, "重命名", "F2", "\uE8AC"),
        (ActionId.Delete, "删除", "Delete", "\uE74D"),
        (ActionId.All, "全选", "Ctrl+A", "\uE8B3")
    ];

    bool interacting;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();

    void CreateActions()
    {
        CreateCenters();
        foreach (var command in Commands)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            panel.Children.Add(new FontIcon { Glyph = command.Icon, FontSize = 14 });
            panel.Children.Add(new TextBlock { Text = command.Label });
            var button = new Button { Content = panel, Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Tag = command.Id, IsEnabled = Available(command.Id) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, command.Label);
            ToolTipService.SetToolTip(button, $"{command.Label} ({command.Shortcut})");
            button.Click += async (_, _) => await InvokeAsync(command.Id);
            Actions.Children.Add(button);
        }
    }

    bool Available(ActionId id) => id switch
    {
        ActionId.Paste or ActionId.All => true,
        ActionId.Rename => Files.SelectedItems.Count == 1,
        _ => Files.SelectedItems.Count > 0
    };

    void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        foreach (var item in args.AddedItems.Concat(args.RemovedItems))
            if (Files.ContainerFromItem(item) is ListViewItem { ContentTemplateRoot: Grid row })
                PaintSelection(row);
        RenderPreview();
        int count = Files.SelectedItems.Count;
        SelectedCount.Text = count == 0 ? "" : $"已选中 {count} 项";
        foreach (var button in Actions.Children.OfType<Button>())
            button.IsEnabled = Model.Idle && Available((ActionId)button.Tag);
    }

    static Entry? Row(object source)
    {
        for (var el = source as DependencyObject; el != null; el = VisualTreeHelper.GetParent(el))
            if (el is ListViewItem { Content: Entry entry }) return entry;
        return null;
    }

    void ContextMenu(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        var row = Row(e.OriginalSource);
        if (row == null) Files.SelectedItems.Clear();
        else if (!Files.SelectedItems.Contains(row)) Files.SelectedItem = row;
        CreateMenu(false).ShowAt(Files, e.GetPosition(Files));
    }

    void MoreActions(object sender, RoutedEventArgs args) => CreateMenu(true).ShowAt(More);

    internal event Action<Entry>? ShareRequested;

    MenuFlyout CreateMenu(bool overflow)
    {
        var menu = new MenuFlyout();
        foreach (var command in Commands.Skip(overflow ? 3 : 0))
        {
            var item = new MenuFlyoutItem { Text = command.Label, KeyboardAcceleratorTextOverride = command.Shortcut,
                Icon = new FontIcon { Glyph = command.Icon }, IsEnabled = Available(command.Id) };
            item.Click += async (_, _) => await InvokeAsync(command.Id);
            menu.Items.Add(item);
        }
        if (Files.SelectedItems.Count > 0)
        {
            if (!overflow && Files.SelectedItems.Count == 1 && Files.SelectedItems[0] is Entry { Folder: true } folder)
            {
                var share = new MenuFlyoutItem { Text = "共享此文件夹", Icon = new FontIcon { Glyph = "\uE72D" } };
                share.Click += (_, _) => ShareRequested?.Invoke(folder);
                menu.Items.Add(share);
            }
            var history = new MenuFlyoutItem { Text = "历史版本" };
            history.Click += async (_,_) => await OpenHub("文件时光机");
            menu.Items.Add(history);
        }
        return menu;
    }

    internal DependencyGraph? LastGraph;

    static bool Down(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    async void Shortcut(object sender, KeyRoutedEventArgs e)
    {
        if (CenterOpen)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                if (Layout.DisplayMode == SplitViewDisplayMode.Overlay && Layout.IsPaneOpen) Layout.IsPaneOpen = false;
                else await LeaveCenter();
            }
            return;
        }
        if (!interacting && Model.Idle && Down(VirtualKey.Menu) && e.Key == VirtualKey.D)
        {
            e.Handled = true;
            BeginEdit();
            return;
        }
        if (interacting || Model.Busy || Down(VirtualKey.Menu) || Down(VirtualKey.Shift)) return;
        if (FilterBox.FocusState != FocusState.Unfocused || Editor.FocusState != FocusState.Unfocused) return;
        for (var el = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject; el != null; el = VisualTreeHelper.GetParent(el))
            if (el is TextBox) return;
        if (!Down(VirtualKey.Control) && PreviewKey(e.Key, e.KeyStatus.WasKeyDown)) { e.Handled = true; return; }
        ActionId? id = (Down(VirtualKey.Control), e.Key) switch
        {
            (true, VirtualKey.C) => ActionId.Copy,
            (true, VirtualKey.X) => ActionId.Cut,
            (true, VirtualKey.V) => ActionId.Paste,
            (true, VirtualKey.A) => ActionId.All,
            (false, VirtualKey.Delete) => ActionId.Delete,
            (false, VirtualKey.F2) => ActionId.Rename,
            _ => null
        };
        if (id == null && e.Key != VirtualKey.F5) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        if (id.HasValue) await InvokeAsync(id.Value);
        else await Model.RefreshCommand.ExecuteAsync(null);
    }

    async Task InvokeAsync(ActionId id)
    {
        if (Model.Busy || interacting || !Available(id) || Model.Current.Length == 0) return;
        interacting = true;
        try
        {
            var selection = Files.SelectedItems.Cast<Entry>().ToArray();
            var paths = selection.Select(i => i.Path).ToArray();
            switch (id)
            {
                case ActionId.All:
                    Files.SelectAll();
                    break;
                case ActionId.Cut:
                case ActionId.Copy:
                    var package = new DataPackage { RequestedOperation = id == ActionId.Cut ?
                        DataPackageOperation.Move : DataPackageOperation.Copy };
                    package.SetStorageItems(await StorageItems(selection), false);
                    Clipboard.SetContent(package);
                    Model.Status = $"{(id == ActionId.Cut ? "已剪切" : "已复制")} {paths.Length} 项";
                    break;
                case ActionId.Paste:
                    var sequence = GetClipboardSequenceNumber();
                    var view = Clipboard.GetContent();
                    if (!view.Contains(StandardDataFormats.StorageItems)) throw new IOException("剪贴板中没有文件。");
                    var operation = view.RequestedOperation == DataPackageOperation.Move ?
                        DataPackageOperation.Move : DataPackageOperation.Copy;
                    if (await Transfer(view, Model.Current, operation) && operation == DataPackageOperation.Move)
                    {
                        view.ReportOperationCompleted(operation);
                        if (sequence != 0 && sequence == GetClipboardSequenceNumber()) Clipboard.Clear();
                    }
                    break;
                case ActionId.Rename:
                    var entry = selection.Single();
                    var input = new TextBox { Text = entry.Name };
                    input.Loaded += (_, _) =>
                    {
                        input.Focus(FocusState.Programmatic);
                        input.Select(0, entry.Folder ? entry.Name.Length : Path.GetFileNameWithoutExtension(entry.Name).Length);
                    };
                    if (await Confirm("重命名", input, "确定") && input.Text != entry.Name)
                        await Modify(FileAction.Rename, paths, input.Text);
                    break;
                case ActionId.Delete:
                    var subject = paths.Length == 1 ? paths[0] : $"选中的 {paths.Length} 个项目";
                    var risks = LastGraph == null ? "可在功能中心分析依赖。" :
                        $"上次扫描发现 {paths.Sum(p => LastGraph.Incoming(p).Count())} 条关联，结果可能过期。{DependencyGraph.Limits}";
                    if (await Confirm("确认删除", $"将{subject}移至回收站？\n若系统提示永久删除，请核对后再决定。\n{risks}", "删除"))
                        await Modify(FileAction.Delete, paths, "");
                    break;
            }
        }
        catch (Exception error) { Model.Status = error.Message; }
        finally { interacting = false; Files.Focus(FocusState.Programmatic); }
    }

    async Task<bool> Confirm(string title, object content, string primary)
    {
        var dialog = new ContentDialog { RequestedTheme = Root.ActualTheme, XamlRoot = Content.XamlRoot, Title = title, Content = content,
            PrimaryButtonText = primary, CloseButtonText = "取消",
            DefaultButton = content is TextBox ? ContentDialogButton.Primary : ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    Task Modify(FileAction action, string[] paths, string target)
    {
        var owner = ownerHandle;
        return Model.ModifyAsync(() => ShellFiles.ExecuteAsync(action, paths, target, owner));
    }

    static async Task<IStorageItem[]> StorageItems(Entry[] entries)
    {
        var items = new List<IStorageItem>();
        foreach (var entry in entries)
            items.Add(entry.Folder ? await StorageFolder.GetFolderFromPathAsync(entry.Path)
                : await StorageFile.GetFileFromPathAsync(entry.Path));
        return items.ToArray();
    }

    void StartDrag(object sender, DragItemsStartingEventArgs e)
    {
        if (Model.Busy || interacting) { e.Cancel = true; return; }
        var entries = e.Items.Cast<Entry>().ToArray();
        activeDrag = dragRows = entries;
        dragView = Model.Entries;
        handledHere = false;
        e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var package = new DataPackage();
                package.SetStorageItems(await StorageItems(entries), false);
                request.SetData(await package.GetView().GetDataAsync(StandardDataFormats.StorageItems));
            }
            catch (Exception error) { DispatcherQueue.TryEnqueue(() => Model.Status = error.Message); }
            finally { deferral.Complete(); }
        });
    }

    Entry[]? dragRows, dragView;
    bool handledHere;
    int shownSlot = -1;
    Storyboard? expand;
    readonly Windows.UI.ViewManagement.UISettings motion = new();

    async void EndDrag(ListViewBase sender, DragItemsCompletedEventArgs e)
    {
        previewOwner?.HidePreview();
        ClearHint();
        activeDrag = dragRows = dragView = null;
        if (!handledHere && e.DropResult == DataPackageOperation.Move && Model.Idle)
            await Model.RefreshCommand.ExecuteAsync(null);
        handledHere = false;
    }

    void ClearHint()
    {
        shownSlot = -1;
        expand?.Stop();
        DropHint.Visibility = Visibility.Collapsed;
    }

    void LeaveList(object sender, DragEventArgs e)
    {
        ClearHint();
        HidePreview();
    }

    void Hint(double y, double height, int slot)
    {
        double top = Math.Clamp(y, 0, Math.Max(0, Files.ActualHeight - height));
        HintTransform.TranslateY = top;
        DropHint.Height = height;
        DropHint.Visibility = Visibility.Visible;
        if (shownSlot == slot) return;
        shownSlot = slot;
        expand?.Stop();
        if (slot < 0 || !motion.AnimationsEnabled) return;
        if (expand == null)
        {
            var animation = new DoubleAnimation
            {
                From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(155),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, HintTransform);
            Storyboard.SetTargetProperty(animation, "ScaleX");
            expand = new Storyboard();
            expand.Children.Add(animation);
        }
        expand.Begin();
    }

    readonly record struct DropPlan(DataPackageOperation Operation, string? Directory = null, int Slot = -1,
        bool FolderTarget = true);

    DropPlan ResolveDrop(object sender, DragEventArgs e)
    {
        if (Model.Busy || interacting || !e.DataView.Contains(StandardDataFormats.StorageItems)) return default;
        var operation = TransferOperation(e.AllowedOperations, true);
        if (sender is Button { Tag: string path }) return new(operation, path);
        bool local = dragRows != null && !Model.Searching;
        if (local && !ReferenceEquals(dragView, Model.Entries)) return default;
        var point = e.GetPosition(Files);
        if (Files.ItemsPanelRoot != null)
        {
            foreach (var element in Files.ItemsPanelRoot.Children)
            {
                if (element is not ListViewItem { Content: Entry row } item || item.ActualHeight <= 0) continue;
                double height = item.ActualHeight;
                double y = e.GetPosition(item).Y;
                if (y < 0 || y >= height) continue;
                int index = Files.IndexFromContainer(item);
                if (index < 0 || index >= Model.Entries.Length || !ReferenceEquals(Model.Entries[index], row)) continue;
                double top = point.Y - y;
                var zone = DropTarget.Hit(row.Folder, y, height);
                if (row.Folder && (!local || zone == DropZone.Folder))
                {
                    if (dragRows?.Contains(row) == true || operation == DataPackageOperation.None) return default;
                    Hint(top, height, -1);
                    return new(operation, row.Path);
                }
                if (!local) break;
                bool after = zone == DropZone.After;
                return Insert(index + (after ? 1 : 0), top + (after ? height : 0));
            }
        }
        if (local)
        {
            int count = Files.Items.Count;
            if (count > 0 && Files.ContainerFromIndex(count - 1) is ListViewItem last)
            {
                double bottom = last.TransformToVisual(Files).TransformPoint(default).Y + last.ActualHeight;
                if (point.Y >= bottom) return Insert(count, bottom);
            }
            return default;
        }
        // Preserve the existing copy default for drops on empty space from another view.
        return new(TransferOperation(e.AllowedOperations, false), Model.Current, FolderTarget: false);

        DropPlan Insert(int slot, double edge)
        {
            if (!e.AllowedOperations.HasFlag(DataPackageOperation.Move)) return default;
            Hint(edge - 1.5, 3, slot);
            return new(DataPackageOperation.Move, Slot: slot);
        }
    }

    void Over(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var plan = ResolveDrop(sender, e);
        e.AcceptedOperation = plan.Operation;
        if (plan.Operation == DataPackageOperation.None || plan.Directory == Model.Current || sender is Button)
            ClearHint();
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = plan.Operation == DataPackageOperation.None;
        e.DragUIOverride.IsContentVisible = activeDrag == null;
        ShowPreview(e, plan);
    }

    async void Receive(object sender, DragEventArgs e)
    {
        e.Handled = true;
        HidePreview();
        var deferral = e.GetDeferral();
        try
        {
            var plan = ResolveDrop(sender, e);
            ClearHint();
            e.AcceptedOperation = plan.Operation;
            if (plan.Operation == DataPackageOperation.None) return;
            handledHere = dragRows != null;
            if (plan.Slot >= 0)
            {
                if (dragRows is { } rows && Model.Reorder(rows, plan.Slot))
                {
                    Files.SelectedItems.Clear();
                    foreach (var row in rows) Files.SelectedItems.Add(row);
                }
                return;
            }
            if (!await Transfer(e.DataView, plan.Directory!, plan.Operation))
                e.AcceptedOperation = DataPackageOperation.None;
        }
        catch (Exception error) { e.AcceptedOperation = DataPackageOperation.None; Model.Status = error.Message; }
        finally { deferral.Complete(); }
    }

    internal Task<bool> CopyFromTab(DataPackageView data) => Transfer(data, Model.Current, DataPackageOperation.Copy);

    Task<bool> Transfer(DataPackageView data, string target, DataPackageOperation operation)
    {
        return ReadAndSchedule();

        async Task<bool> ReadAndSchedule()
        {
            var items = await data.GetStorageItemsAsync();
            return await Schedule(items.Select(i => i.Path).ToArray(), target, operation == DataPackageOperation.Move);
        }
    }
}
