using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
            button.IsEnabled = Model.Idle && inlineMode == InlineMode.None && Available((ActionId)button.Tag);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();

    bool Available(ActionId id) => Model.InBin ? id == ActionId.All || id == ActionId.Delete && listingRows.SelectionCount > 0 : id switch
    {
        ActionId.Paste or ActionId.All => true,
        _ => listingRows.SelectionCount > 0
    };

    void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        CancelSystemMenu();
        if (Files.ItemsPanelRoot is { } panel)
            foreach (var item in panel.Children)
                if (item is ListViewItem { ContentTemplateRoot: Grid row } container)
                    PaintSelection(row, listingRows.IsSelected(Files.IndexFromContainer(container)));
        UpdateQuickActions();
        RenderPreview();
        if (!selectionSummaryPending)
            selectionSummaryPending = DispatcherQueue.TryEnqueue(UpdateSelectionSummary);
    }

    static Entry? Row(object source)
    {
        for (var el = source as DependencyObject; el != null; el = VisualTreeHelper.GetParent(el))
            if (el is Button { Name: "GroupHeading" }) return null;
            else if (el is ListViewItem { Content: Entry entry }) return entry;
        return null;
    }

    void ContextMenu(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (InUse) return;
        var row = Row(e.OriginalSource);
        if (row == null) ClearSelection();
        else if (!listingRows.IsSelected(listingRows.IndexOf(row))) Files.SelectedItem = row;
        if (row != null && !Model.InBin && Down(VirtualKey.Shift))
        {
            ShowSystemMenu(SelectedRows(), true);
            return;
        }
        CreateMenu().ShowAt(Files, e.GetPosition(Files));
    }

    FrameworkElement KeyboardMenuTarget(DependencyObject? focus)
    {
        if (listingRows.SelectionCount == 0) return Files;
        var (first, last) = Files.ItemsPanelRoot switch
        {
            ItemsStackPanel rows => (rows.FirstVisibleIndex, rows.LastVisibleIndex),
            ItemsWrapGrid tiles => (tiles.FirstVisibleIndex, tiles.LastVisibleIndex),
            _ => (-1, -1)
        };
        if (first < 0) return Files;
        for (var el = focus; el != null && el != Files; el = VisualTreeHelper.GetParent(el))
        {
            if (el is not ListViewItem item) continue;
            int index = Files.IndexFromContainer(item);
            if (index >= first && index <= last && listingRows.IsSelected(index)) return item;
            break;
        }
        // Only inspect visible rows. A keyboard menu should never scroll the list.
        for (int i = first; i <= last; i++)
            if (listingRows.IsSelected(i) && Files.ContainerFromIndex(i) is ListViewItem row) return row;
        return Files;
    }

    MenuFlyout OpenKeyboardMenu(DependencyObject? focus)
    {
        var target = KeyboardMenuTarget(focus);
        var menu = CreateMenu();
        var options = new FlyoutShowOptions { ShowMode = FlyoutShowMode.Standard };
        if (target == Files) options.Position = new Windows.Foundation.Point(12, 12);
        else
        {
            options.Position = new Windows.Foundation.Point(Math.Min(32, target.ActualWidth / 2), target.ActualHeight);
            options.ExclusionRect = new Windows.Foundation.Rect(0, 0, target.ActualWidth, target.ActualHeight);
        }
        menu.ShowAt(target, options);
        return menu;
    }

    void MoreActions(object sender, RoutedEventArgs args)
    {
        if (InUse) return;
        CreateMenu().ShowAt(More);
    }

    internal event Action<Entry>? ShareRequested;

    internal event Action<Entry[]>? PinRequested;

    MenuFlyout CreateMenu()
    {
        var menu = Motion.Menu();
        menu.Opened += (_, _) => fileMenuOpen = true;
        menu.Closed += (_, _) => fileMenuOpen = false;
        if (Model.InBin)
        {
            var restore = new MenuFlyoutItem { Text = T("恢复"), IsEnabled = listingRows.SelectionCount > 0 };
            restore.Click += async (_, _) => await Model.RestoreItems(SelectedRows());
            menu.Items.Add(restore);
            var purge = new MenuFlyoutItem { Text = T("永久删除"), IsEnabled = Available(ActionId.Delete),
                KeyboardAcceleratorTextOverride = "Delete" };
            purge.Click += async (_, _) => await InvokeAsync(ActionId.Delete);
            menu.Items.Add(purge);
            return menu;
        }
        AddExplorerActions(menu);
        int position = listingRows.SelectionCount == 1 ? 1 : 0;
        foreach (var command in Commands.Where(c => c.Id != ActionId.All && Available(c.Id)))
        {
            var item = new MenuFlyoutItem { Text = command.Id == ActionId.Rename && listingRows.SelectionCount > 1 ? T("批量重命名") : command.Label, KeyboardAcceleratorTextOverride = command.Shortcut,
                Icon = new FontIcon { Glyph = command.Icon }, IsEnabled = Available(command.Id) };
            item.Click += async (_, _) => await InvokeAsync(command.Id);
            menu.Items.Insert(position++, item);
        }
        menu.Items.Insert(position, new MenuFlyoutSeparator());
        if (listingRows.SelectionCount > 0)
        {
            if (listingRows.SelectionCount == 1 && listingRows.FirstSelected is Entry { Folder: true } folder)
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
        if (e.Key == VirtualKey.Escape && (StopEdit() || CancelSystemMenu() || Model.CancelNavigation()))
        {
            e.Handled = true;
            return;
        }
        if (!CanNavigate || Down(VirtualKey.Shift)) return;
        bool alt = Down(VirtualKey.Menu), ctrl = Down(VirtualKey.Control);
        if (!alt && (ctrl && e.Key == VirtualKey.E || !ctrl && e.Key == VirtualKey.F3))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown)
            {
                Model.CancelNavigation();
                FocusSearchBox();
            }
            return;
        }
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
        if (e.Key == VirtualKey.Escape && (StopEdit() || CancelSystemMenu() || Model.CancelNavigation()))
        {
            e.Handled = true;
            return;
        }
        if (PropertyHost.Child != null)
        {
            var focus = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
            while (focus != null && focus != PropertyHost && focus != Root && focus is not TextBox)
                focus = VisualTreeHelper.GetParent(focus);
            if (e.Key == VirtualKey.Escape && focus is not TextBox)
            {
                e.Handled = true;
                CloseProperties();
                if (focus == PropertyHost) FocusList();
                return;
            }
            if (focus == PropertyHost) return;
        }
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
        if (e.Key == VirtualKey.Escape && destinationSources.Length > 0)
        {
            e.Handled = true;
            CancelDestination(sender, e);
            return;
        }
        if (!Model.InComputer && !Model.InBin && ExplorerShortcut(e)) return;
        if (!ctrl && !Down(VirtualKey.Menu) && Down(VirtualKey.Shift) && e.Key == VirtualKey.Delete)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) await InvokeAsync(ActionId.Delete, permanent: true);
            return;
        }
        if (Down(VirtualKey.Menu) || Down(VirtualKey.Shift)) return;
        if (Model.InComputer && e.Key != VirtualKey.F5) return;
        if (!ctrl && PreviewKey(e.Key, e.KeyStatus.WasKeyDown)) { e.Handled = true; return; }
        if (!ctrl && !e.KeyStatus.WasKeyDown && e.Key == VirtualKey.Escape && CancelCut())
        {
            e.Handled = true;
            return;
        }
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

    async Task InvokeAsync(ActionId id, bool permanent = false)
    {
        if (Model.InComputer || InUse || !Available(id) || Model.Current.Length == 0) return;
        if (id == ActionId.Delete)
        {
            await DeleteSelection(SelectedRows(), permanent || Model.InBin);
            return;
        }
        if (id == ActionId.Rename)
        {
            var selected = SelectedRows();
            if (selected.Length == 1)
            {
                BeginRename(selected[0]);
                return;
            }
        }
        if (id is ActionId.Copy or ActionId.Cut)
        {
            await CopySelection(SelectedRows(), id == ActionId.Cut);
            return;
        }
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
                case ActionId.Paste:
                    _ = PasteFiles(Model.Current);
                    break;
                case ActionId.Rename:
                    if (selection.Length > 1) await RenameMany(selection);
                    break;
            }
        }
        catch (Exception error) { Model.Error = error.Message; }
        finally { interacting = false; if (inlineMode == InlineMode.None) Files.Focus(FocusState.Programmatic); }
    }

    async Task<bool> Confirm(string title, object content, string primary)
    {
        var dialog = new ContentDialog { RequestedTheme = Root.ActualTheme, XamlRoot = Content.XamlRoot, Title = title, Content = content,
            PrimaryButtonText = primary, CloseButtonText = T("取消"),
            DefaultButton = content is TextBox ? ContentDialogButton.Primary : ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    static readonly HashSet<string> deletingPaths = new(StringComparer.OrdinalIgnoreCase);

    CancellationTokenSource? preparingDeletion;

    async Task<DeletionPlan?> PrepareDeletion(Entry[] selection, bool permanent, string origin)
    {
        using var check = new CancellationTokenSource();
        preparingDeletion = check;
        var previous = Model.Status;
        string? shown = null;
        void Report(int count)
        {
            if (preparingDeletion != check || check.IsCancellationRequested || Model.Current != origin || Model.Busy) return;
            UpdateNavigation();
            Model.Status = shown = F("正在核对待删除项目 · {0:N0} 项", count);
        }
        try
        {
            if (selection.Length >= 128 || permanent && selection.Any(row => row.Folder)) Report(0);
            var progress = new Progress<int>(Report);
            var plan = await Task.Run(() => DeletionPlan.Capture(selection, permanent, check.Token, progress), check.Token);
            check.Token.ThrowIfCancellationRequested();
            return plan;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            if (Model.Current == origin && !Model.Busy) Model.Status = T("已取消");
            return null;
        }
        finally
        {
            preparingDeletion = null;
            if (shown != null && Model.Current == origin && Model.Status == shown) Model.Status = previous;
            UpdateNavigation();
        }
    }

    async Task DeleteSelection(Entry[] selection, bool permanent)
    {
        if (selection.Length == 0 || preparingDeletion != null) return;
        bool inBin = Model.InBin;
        string origin = Model.Current;
        var paths = selection.Select(row => row.Path).ToArray();
        if (paths.Any(deletingPaths.Contains)) return;
        deletingPaths.UnionWith(paths);
        PathEdit? edit = null;
        bool finished = false;
        try
        {
            var plan = await PrepareDeletion(selection, permanent, origin);
            if (plan == null) return;
            if (permanent || preferences.ConfirmRecycle)
            {
                if (!IsLoaded || !tabActive || Model.Current != origin) return;
                var names = string.Join("\n", selection.Take(3).Select(row => row.OriginalPath ?? row.Path));
                if (paths.Length > 3) names += "\n…";
                if (plan.Count > paths.Length) names += "\n" + F("含子项共 {0:N0} 项", plan.Count);
                if (permanent) names += "\n" + T("删除后无法还原。");
                if (!await Confirm(F(permanent ? "永久删除 {0} 项？" : "将 {0} 项移入回收站？", paths.Length),
                    new TextBlock { Text = names, TextWrapping = TextWrapping.Wrap }, T(permanent ? "永久删除" : "删除"))) return;
            }
            void ReportDeletion(int count)
            {
                if (!finished && Model.Current == origin)
                    Model.Status = F("正在删除 {0} / {1} 项", Math.Min(count, plan.Count), plan.Count);
            }
            var progress = new Progress<int>(ReportDeletion);
            if (inBin)
            {
                ReportDeletion(0);
                await ShellFiles.PurgeAsync(plan, progress);
            }
            else
            {
                using var check = new CancellationTokenSource();
                preparingDeletion = check;
                var snapshots = new Progress<(int Completed, int Total)>(value =>
                {
                    if (preparingDeletion != check || check.IsCancellationRequested || Model.Current != origin) return;
                    UpdateNavigation();
                    Model.Status = F("正在保存版本 · {0:N0} / {1:N0}", value.Completed, value.Total);
                });
                void BeginDelete()
                {
                    if (preparingDeletion == check) preparingDeletion = null;
                    UpdateNavigation();
                    ReportDeletion(0);
                }
                try
                {
                    await ShellFiles.DeleteAsync(plan, ownerHandle, progress, check.Token, snapshots, BeginDelete);
                }
                catch (OperationCanceledException error) when (check.IsCancellationRequested &&
                    error.CancellationToken == check.Token && plan.Completed == 0)
                {
                    if (Model.Current == origin) Model.Status = T("已取消");
                    return;
                }
                finally
                {
                    if (preparingDeletion == check)
                    {
                        preparingDeletion = null;
                        UpdateNavigation();
                    }
                    if (!permanent) edit = await RecordDeletion(plan);
                }
            }
            finished = true;
            if (IsLoaded && Model.Current == origin && !InUse && !Model.Searching)
            {
                await RefreshListing();
                if (Model.Current == origin && Model.Error.Length == 0)
                {
                    Model.Status = F(permanent ? "已永久删除 {0} 项" : "已移入回收站 {0} 项", paths.Length);
                    if (edit != null && PendingEdit(false)?.Edit == edit) OfferUndo(edit, Model.Status);
                }
            }
        }
        catch (Exception error)
        {
            finished = true;
            if (IsLoaded && Model.Current == origin && !InUse && !Model.Searching) await RefreshListing();
            Model.Error = error.Message;
            if (edit != null && PendingEdit(false)?.Edit == edit && IsLoaded && Model.Current == origin)
                OfferUndo(edit, F("已移入回收站 {0} 项", edit.Count));
        }
        finally { deletingPaths.ExceptWith(paths); }
    }

    static async Task<IStorageItem[]> StorageItems(Entry[] entries)
    {
        var items = new IStorageItem[entries.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, entries.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, token) =>
            {
                var entry = entries[i];
                items[i] = entry.Folder ? await StorageFolder.GetFolderFromPathAsync(entry.Path).AsTask(token)
                    : await StorageFile.GetFileFromPathAsync(entry.Path).AsTask(token);
            });
        return items;
    }

    void StartDrag(object sender, DragItemsStartingEventArgs e)
    {
        if (boxPointer != null || InUse) { e.Cancel = true; return; }
        // WinUI omits SelectedItems for a virtualized selection. If the drag
        // started on a different, unselected row, only that row can be dragged.
        var entries = SelectedRows();
        if (e.Items is { Count: 1 } && e.Items[0] is Entry origin && !entries.Contains(origin))
            entries = [origin];
        if (entries.Length == 0) { e.Cancel = true; return; }
        activeDrag = dragRows = entries;
        sourceRoot = DropTarget.CommonRoot(entries);
        dragView = Model.Entries;
        handledHere = false;
        if (Model.InBin)
        {
            e.Data.RequestedOperation = DataPackageOperation.Move;
            e.Data.SetData(RestoreFormat, "restore");
            return;
        }
        e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move | DataPackageOperation.Link;
        e.Data.SetData(InternalDragFormat, true);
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
        sourceRoot = null;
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

    readonly record struct DropPlan(DataPackageOperation Operation, string? Directory = null, int Slot = -1);

    DropPlan ResolveDrop(object sender, DragEventArgs e)
    {
        bool place = sender is Button or TextBlock;
        if ((Model.InBin || Model.InComputer) && !place) return default;
        if (InUse || !e.DataView.Contains(RestoreFormat) && !e.DataView.Contains(StandardDataFormats.StorageItems)) return default;
        var operation = TransferOperation(e.AllowedOperations, Model.Current);
        if (place && sender is FrameworkElement { Tag: string path })
        {
            operation = TransferOperation(e.AllowedOperations, path);
            if (SameFolderMove(operation, path)) return default;
            return new(operation, path);
        }
        if (dragRows != null && !ReferenceEquals(dragView, Model.Entries)) return default;
        bool local = dragRows != null && !Model.Searching && !Model.Grouped && operation == DataPackageOperation.Move;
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
                if (viewMode == 0 && row.HasGroupLabel)
                {
                    if (y < GroupHeight) break;
                    top += GroupHeight;
                    y -= GroupHeight;
                    height -= GroupHeight;
                }
                if (row.Folder) operation = TransferOperation(e.AllowedOperations, row.Path);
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
                    if (dragRows?.Contains(row) == true || operation == DataPackageOperation.None ||
                        SameFolderMove(operation, row.Path)) return default;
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
        var fallback = TransferOperation(e.AllowedOperations, Model.Current);
        if (SameFolderMove(fallback, Model.Current)) return default;
        return new(fallback, Model.Current);

        bool SameFolderMove(DataPackageOperation candidate, string directory) =>
            candidate == DataPackageOperation.Move && activeDrag is { Length: > 0 } rows &&
            rows.All(row => row.OriginalPath == null &&
                string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(row.Path)),
                    Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase));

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
                    var selected = rows.ToHashSet(ReferenceEqualityComparer.Instance);
                    SelectMatching(selected.Contains);
                }
                return;
            }
            if (!await DropFiles(e.DataView, plan.Directory!, plan.Operation))
                e.AcceptedOperation = DataPackageOperation.None;
        }
        catch (Exception error) { e.AcceptedOperation = DataPackageOperation.None; Model.Error = error.Message; }
        finally { deferral.Complete(); }
    }

    internal Task<bool> DropFiles(DataPackageView data, string target, DataPackageOperation operation)
    {
        if (operation == DataPackageOperation.None || target is Browser.Bin or Browser.Computer) return Task.FromResult(false);
        // Capture the immutable path selection before the drag ends. No StorageItem round trip or
        // drag deferral while an internal job waits for the user to resolve a name conflict.
        if (data.Contains(InternalDragFormat) && activeDrag is { Length: > 0 } rows)
        {
            if (operation == DataPackageOperation.Move && rows.All(row =>
                row.Location.Equals(target, StringComparison.OrdinalIgnoreCase))) return Task.FromResult(false);
            if (operation == DataPackageOperation.Link) _ = CreateLinks(rows, target);
            else _ = Schedule(rows.Select(row => row.Path).ToArray(), target, operation == DataPackageOperation.Move);
            return Task.FromResult(true);
        }
        return Transfer(data, target, operation);
    }

    async Task<bool> CreateLinks(Entry[] rows, string target)
    {
        try
        {
            await Task.Run(() =>
            {
                foreach (var row in rows) ShellLink.CreateIn(row, target);
            });
            if (Model.Current == target && !InUse && !Model.Searching) await RefreshListing();
            return true;
        }
        catch (Exception error) { Model.Error = error.Message; return false; }
    }

    async Task<bool> Transfer(DataPackageView data, string target, DataPackageOperation operation)
    {
        if (target is Browser.Bin or Browser.Computer) return false;
        if (data.Contains(RestoreFormat) && activeDrag is { Length: > 0 } recycled && recycled.All(e => e.OriginalPath != null))
            return await Model.RestoreItems(recycled, target);
        var items = await data.GetStorageItemsAsync();
        if (operation == DataPackageOperation.Link)
            return await CreateLinks(items.Select(i => new Entry(i.Path, i.IsOfType(StorageItemTypes.Folder), "")).ToArray(), target);
        return await Schedule(items.Select(i => i.Path).ToArray(), target, operation == DataPackageOperation.Move);
    }
}
