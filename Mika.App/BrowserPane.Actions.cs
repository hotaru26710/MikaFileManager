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
        (ActionId.Cut, T("剪切"), "Ctrl+X", "\uE8C6"),
        (ActionId.Copy, T("复制"), "Ctrl+C", "\uE8C8"),
        (ActionId.Paste, T("粘贴"), "Ctrl+V", "\uE77F"),
        (ActionId.Rename, T("重命名"), "F2", "\uE8AC"),
        (ActionId.Delete, T("删除"), "Delete", "\uE74D"),
        (ActionId.All, T("全选"), "Ctrl+A", "\uE8B3")
    ];

    bool interacting, fileMenuOpen;

    void BuildQuickActions()
    {
        foreach (var (id, label, shortcut, icon) in Commands)
        {
            if (id is not (ActionId.Copy or ActionId.Rename or ActionId.Delete)) continue;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(new FontIcon { Glyph = icon, FontSize = 15, VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = label });
            var button = new Button { Content = content, Tag = id, IsEnabled = false,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, $"{label} ({shortcut})");
            button.Click += async (_, _) => await InvokeAsync(id);
            QuickActions.Children.Add(button);
        }
    }

    void ToolbarSizeChanged(object sender, SizeChangedEventArgs args)
    {
        PreviewLabel.Visibility = Show(args.NewSize.Width >= 390);
        if ((args.PreviousSize.Width >= 620) != (args.NewSize.Width >= 620))
            QuickActions.Visibility = Show(args.NewSize.Width >= 620 && !Model.InBin);
    }

    void UpdateQuickActions()
    {
        QuickActions.Visibility = Show(FileToolbar.ActualWidth >= 620 && !Model.InBin);
        foreach (Button button in QuickActions.Children)
            button.IsEnabled = Model.Idle && Available((ActionId)button.Tag);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();

    bool Available(ActionId id) => Model.InBin ? id == ActionId.All : id switch
    {
        ActionId.Paste or ActionId.All => true,
        _ => Files.SelectedItems.Count > 0
    };

    void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (args.AddedItems.Count + args.RemovedItems.Count > 8 && Files.ItemsPanelRoot is { } panel)
        {
            // Select-all may affect thousands of rows. Recycled rows repaint on RowChanged.
            foreach (var item in panel.Children)
                if (item is ListViewItem { ContentTemplateRoot: Grid row } container)
                    PaintSelection(row, isSelected: container.IsSelected);
        }
        else
        {
            foreach (var item in args.AddedItems.Concat(args.RemovedItems))
                if (Files.ContainerFromItem(item) is ListViewItem { ContentTemplateRoot: Grid row })
                    PaintSelection(row);
        }
        UpdateQuickActions();
        RenderPreview();
        if (!selectionSummaryPending)
            selectionSummaryPending = DispatcherQueue.TryEnqueue(UpdateSelectionSummary);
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
        if (Model.Busy) return;
        var row = Row(e.OriginalSource);
        if (row == null) Files.SelectedItems.Clear();
        else if (!Files.SelectedItems.Contains(row)) Files.SelectedItem = row;
        if (row != null && !Model.InBin && Down(VirtualKey.Shift))
        {
            ShowSystemMenu(SelectedRows(), true);
            return;
        }
        CreateMenu().ShowAt(Files, e.GetPosition(Files));
    }

    void MoreActions(object sender, RoutedEventArgs args) => CreateMenu().ShowAt(More);

    internal event Action<Entry>? ShareRequested;

    internal event Action<Entry[]>? PinRequested;

    MenuFlyout CreateMenu()
    {
        var menu = Motion.Menu();
        menu.Opened += (_, _) => fileMenuOpen = true;
        menu.Closed += (_, _) => fileMenuOpen = false;
        if (Model.InBin)
        {
            var restore = new MenuFlyoutItem { Text = T("恢复"), IsEnabled = Files.SelectedItems.Count > 0 };
            restore.Click += async (_, _) => await Model.RestoreItems(SelectedRows());
            menu.Items.Add(restore);
            return menu;
        }
        AddExplorerActions(menu);
        int position = Files.SelectedItems.Count == 1 ? 1 : 0;
        foreach (var command in Commands.Where(c => c.Id != ActionId.All && Available(c.Id)))
        {
            var item = new MenuFlyoutItem { Text = command.Id == ActionId.Rename && Files.SelectedItems.Count > 1 ? T("批量重命名") : command.Label, KeyboardAcceleratorTextOverride = command.Shortcut,
                Icon = new FontIcon { Glyph = command.Icon }, IsEnabled = Available(command.Id) };
            item.Click += async (_, _) => await InvokeAsync(command.Id);
            menu.Items.Insert(position++, item);
        }
        menu.Items.Insert(position, new MenuFlyoutSeparator());
        if (Files.SelectedItems.Count > 0)
        {
            if (Files.SelectedItems.Count == 1 && Files.SelectedItems[0] is Entry { Folder: true } folder)
            {
                var share = new MenuFlyoutItem { Text = T("共享此文件夹"), Icon = new FontIcon { Glyph = "\uE72D" } };
                share.Click += (_, _) => ShareRequested?.Invoke(folder);
                menu.Items.Add(share);
            }
            if (OtherPane?.Invoke() is { } other)
            {
                var copy = new MenuFlyoutItem { Text = T("复制到另一栏") };
                copy.Click += async (_, _) => await CopyAcross(other);
                menu.Items.Insert(0, copy);
            }
            var previewItem = new MenuFlyoutItem { Text = PreviewOpen || floating != null ? T("关闭预览") : T("预览"), KeyboardAcceleratorTextOverride = "Space" };
            previewItem.Click += (_, _) => PreviewKey(VirtualKey.Space, false);
            menu.Items.Add(previewItem);
            var entries = References();
            var copyText = new MenuFlyoutSubItem { Text = T("复制为文本") };
            foreach (var mode in new[] { "名称", "名称（不含扩展名）", "完整路径" })
            {
                var option = new MenuFlyoutItem { Text = T(mode) };
                option.Click += (_, _) =>
                {
                    try
                    {
                        var package = new DataPackage();
                        package.SetText(string.Join(Environment.NewLine, entries.Select(e => mode switch
                        {
                            "完整路径" => e.Path,
                            "名称（不含扩展名）" when !e.Folder && e.Name.LastIndexOf('.') > 0 => Path.GetFileNameWithoutExtension(e.Name),
                            _ => e.Name
                        })));
                        Clipboard.SetContent(package);
                        Model.Status = F("已复制 {0} 项{1}", entries.Length, T(mode));
                    }
                    catch (Exception error) { Model.Error = error.Message; }
                };
                copyText.Items.Add(option);
            }
            menu.Items.Add(copyText);
            var pin = new MenuFlyoutItem { Text = T("加入工作区") };
            pin.Click += (_, _) => PinRequested?.Invoke(entries);
            menu.Items.Add(pin);
        }
        return menu;
    }

    internal DependencyGraph? LastGraph;

    static bool Down(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    internal async void NavigationShortcut(KeyRoutedEventArgs e)
    {
        if (InUse || Down(VirtualKey.Shift)) return;
        bool alt = Down(VirtualKey.Menu), ctrl = Down(VirtualKey.Control);
        if (alt == ctrl) return;
        if ((alt && e.Key == VirtualKey.D) || (ctrl && e.Key == VirtualKey.L))
        {
            e.Handled = true;
            BeginEdit();
            return;
        }
        if (!alt) return;
        if (e.Key == VirtualKey.Home)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) await Model.Navigate(Browser.Computer);
            return;
        }
        var command = e.Key switch
        {
            VirtualKey.Left when Back.IsEnabled => Model.BackCommand,
            VirtualKey.Right when Forward.IsEnabled => Model.ForwardCommand,
            VirtualKey.Up when Up.IsEnabled => Model.UpCommand,
            _ => null
        };
        if (command == null) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        await command.ExecuteAsync(null);
        if (IsLoaded && Model.Idle) FocusList();
    }

    async void Shortcut(object sender, KeyRoutedEventArgs e)
    {
        if (archiveRequest != null && e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CancelArchive(sender, e);
            return;
        }
        if (!InUse && !Model.InComputer && Down(VirtualKey.Menu) && e.Key == VirtualKey.P)
        {
            if (!e.KeyStatus.WasKeyDown) TogglePreview(sender, e);
            e.Handled = true;
            return;
        }
        if (InUse) return;
        bool ctrl = Down(VirtualKey.Control);
        if (FilterBox.FocusState != FocusState.Unfocused || Editor.FocusState != FocusState.Unfocused) return;
        for (var el = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject; el != null; el = VisualTreeHelper.GetParent(el))
            if (el is TextBox) return;
        if (!Model.InComputer && !Model.InBin && ExplorerShortcut(e)) return;
        if (Down(VirtualKey.Menu) || Down(VirtualKey.Shift)) return;
        if (Model.InComputer && e.Key != VirtualKey.F5) return;
        if (!ctrl && PreviewKey(e.Key, e.KeyStatus.WasKeyDown)) { e.Handled = true; return; }
        ActionId? id = (ctrl, e.Key) switch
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
        if (Model.InComputer || Model.Busy || interacting || !Available(id) || Model.Current.Length == 0) return;
        interacting = true;
        try
        {
            if (id == ActionId.All)
            {
                Files.SelectAll();
                return;
            }
            Entry[] selection = id == ActionId.Paste ? [] : SelectedRows();
            switch (id)
            {
                case ActionId.Cut:
                case ActionId.Copy:
                    var package = new DataPackage { RequestedOperation = id == ActionId.Cut ?
                        DataPackageOperation.Move : DataPackageOperation.Copy };
                    package.SetStorageItems(await StorageItems(selection), false);
                    Clipboard.SetContent(package);
                    Model.Status = T(id == ActionId.Cut ? "已剪切" : "已复制") + " · " + F("{0} 项", selection.Length);
                    break;
                case ActionId.Paste:
                    var sequence = GetClipboardSequenceNumber();
                    var view = Clipboard.GetContent();
                    if (!view.Contains(StandardDataFormats.StorageItems)) throw new IOException(T("剪贴板中没有文件。"));
                    var operation = view.RequestedOperation == DataPackageOperation.Move ?
                        DataPackageOperation.Move : DataPackageOperation.Copy;
                    if (await Transfer(view, Model.Current, operation) && operation == DataPackageOperation.Move)
                    {
                        view.ReportOperationCompleted(operation);
                        if (sequence != 0 && sequence == GetClipboardSequenceNumber()) Clipboard.Clear();
                    }
                    break;
                case ActionId.Rename:
                    if (selection.Length > 1)
                    {
                        await RenameMany(selection);
                        break;
                    }
                    var entry = selection.Single();
                    var input = new TextBox { Text = entry.Name };
                    input.Loaded += (_, _) =>
                    {
                        input.Focus(FocusState.Programmatic);
                        input.Select(0, entry.Folder ? entry.Name.Length : Path.GetFileNameWithoutExtension(entry.Name).Length);
                    };
                    if (await Confirm(T("重命名"), input, T("确定")) && input.Text != entry.Name)
                    {
                        await Modify(FileAction.Rename, [entry.Path], input.Text);
                        if (Model.Error.Length == 0) SelectPath(Path.Combine(entry.Location, input.Text));
                    }
                    break;
                case ActionId.Delete:
                    var sample = string.Join("\n", selection.Take(4).Select(i => i.Path));
                    if (selection.Length > 4) sample += "\n" + F("另有 {0} 项", selection.Length - 4);
                    var warning = new TextBlock
                    {
                        Text = T("将请求系统移入回收站。如果系统提示永久删除，确认后将无法从回收站还原。") + "\n\n" + sample,
                        TextWrapping = TextWrapping.Wrap, MaxWidth = 440, MaxLines = 14, TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    if (await Confirm(F("删除这 {0} 项？", selection.Length), warning, T("删除")))
                        await Modify(FileAction.Delete, selection.Select(i => i.Path).ToArray(), "");
                    break;
            }
        }
        catch (Exception error) { Model.Error = error.Message; }
        finally { interacting = false; Files.Focus(FocusState.Programmatic); }
    }

    async Task<bool> Confirm(string title, object content, string primary)
    {
        var dialog = new ContentDialog { RequestedTheme = Root.ActualTheme, XamlRoot = Content.XamlRoot, Title = title, Content = content,
            PrimaryButtonText = primary, CloseButtonText = T("取消"),
            DefaultButton = content is TextBox ? ContentDialogButton.Primary : ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    Task Modify(FileAction action, string[] paths, string target)
    {
        var owner = ownerHandle;
        Task Execute() => ShellFiles.ExecuteAsync(action, paths, target, owner);
        return Model.ModifyAsync(() => action == FileAction.Rename
            ? TrackEdit(T("重命名"), [(paths[0], Path.Combine(Path.GetDirectoryName(paths[0])!, target))], Execute)
            : TrackDeletion(paths, Execute));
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
        if (boxPointer != null || Model.Busy || interacting) { e.Cancel = true; return; }
        var entries = e.Items.Cast<Entry>().ToArray();
        activeDrag = dragRows = entries;
        dragView = Model.Entries;
        handledHere = false;
        if (Model.InBin)
        {
            e.Data.RequestedOperation = DataPackageOperation.Move;
            e.Data.SetData(RestoreFormat, "restore");
            return;
        }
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
            catch (Exception error) { DispatcherQueue.TryEnqueue(() => Model.Error = error.Message); }
            finally { deferral.Complete(); }
        });
    }

    internal const string RestoreFormat = "Mika.RecycleItems";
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

    void Hint(double y, double height, int slot, double x = 0, double width = double.NaN)
    {
        DropHint.Width = width;
        DropHint.HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        DropHint.Margin = double.IsNaN(width) ? new Thickness(14, 0, 22, 0) : new Thickness(x + 8, 0, 0, 0);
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
                From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(100),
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
        bool place = sender is Button or TextBlock;
        if ((Model.InBin || Model.InComputer) && !place) return default;
        if (Model.Busy || interacting || !e.DataView.Contains(RestoreFormat) && !e.DataView.Contains(StandardDataFormats.StorageItems)) return default;
        var operation = TransferOperation(e.AllowedOperations, true);
        if (place && sender is FrameworkElement { Tag: string path }) return new(operation, path);
        bool local = dragRows != null && !Model.Searching;
        if (local && !ReferenceEquals(dragView, Model.Entries)) return default;
        var point = e.GetPosition(Files);
        if (Files.ItemsPanelRoot != null)
        {
            foreach (var element in Files.ItemsPanelRoot.Children)
            {
                if (element is not ListViewItem { Content: Entry row } item || item.ActualHeight <= 0) continue;
                double height = item.ActualHeight;
                var position = e.GetPosition(item);
                if (viewMode != 0 && (position.X < 0 || position.X >= item.ActualWidth)) continue;
                double y = position.Y;
                if (y < 0 || y >= height) continue;
                int index = Files.IndexFromContainer(item);
                if (index < 0 || index >= Model.Entries.Length || !ReferenceEquals(Model.Entries[index], row)) continue;
                double top = point.Y - y;
                if (viewMode != 0)
                {
                    if (!row.Folder) break;
                    if (dragRows?.Contains(row) == true || operation == DataPackageOperation.None) return default;
                    Hint(top, height, -1, point.X - position.X, item.ActualWidth);
                    return new(operation, row.Path);
                }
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
            if (viewMode != 0) return default;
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
        if (plan.Operation == DataPackageOperation.None || plan.Directory == Model.Current || sender is Button or TextBlock)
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
        catch (Exception error) { e.AcceptedOperation = DataPackageOperation.None; Model.Error = error.Message; }
        finally { deferral.Complete(); }
    }

    internal Task<bool> CopyFromTab(DataPackageView data) => Transfer(data, Model.Current, DataPackageOperation.Copy);

    Task<bool> Transfer(DataPackageView data, string target, DataPackageOperation operation)
    {
        return ReadAndSchedule();

        async Task<bool> ReadAndSchedule()
        {
            if (target == Browser.Bin) return false;
            if (data.Contains(RestoreFormat) && activeDrag is { Length: > 0 } recycled && recycled.All(e => e.OriginalPath != null))
                return await Model.RestoreItems(recycled, target);
            var items = await data.GetStorageItemsAsync();
            return await Schedule(items.Select(i => i.Path).ToArray(), target, operation == DataPackageOperation.Move);
        }
    }
}
