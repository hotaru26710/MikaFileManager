using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Mika.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Mika;

public sealed partial class BrowserPane
{
    internal event Action<string>? FolderTabRequested;
    internal event Action<string>? TogglePinRequested;

    internal void LoadPins(string[]? paths)
    {
        PinnedPlaces.Children.Clear();
        foreach (var path in paths ?? [])
        {
            var name = Path.GetFileName(path);
            Add(PinnedPlaces, name.Length > 0 ? name : path, path);
        }
        PinnedPlaces.Visibility = Show(PinnedPlaces.Children.Count > 0);
        var selected = CurrentPlaceButton();
        foreach (var button in Drives.Children.Concat(Places.Children).Concat(PinnedPlaces.Children).OfType<Button>())
            UpdatePlace(button, selected);
    }

    bool IsPinned(string path) => PinnedPlaces.Children.OfType<Button>().Any(button =>
        path.Equals((string)button.Tag, StringComparison.OrdinalIgnoreCase));

    void PlaceMenu(FrameworkElement button, string path)
    {
        ToolTipService.SetToolTip(button, path);
        button.RightTapped += (_, e) =>
        {
            e.Handled = true;
            var menu = Motion.Menu();
            var open = new MenuFlyoutItem { Text = T("在新标签页中打开") };
            open.Click += (_, _) => FolderTabRequested?.Invoke(path);
            menu.Items.Add(open);
            if (path is not (Browser.Computer or Browser.Bin))
            {
                if (button.Parent == PinnedPlaces)
                {
                    var unpin = new MenuFlyoutItem { Text = T("从快速访问取消固定") };
                    unpin.Click += (_, _) => TogglePinRequested?.Invoke(path);
                    menu.Items.Add(unpin);
                }
                var properties = new MenuFlyoutItem { Text = T("属性") };
                properties.Click += (_, _) => ShowProperties([new(path, true, "")]);
                menu.Items.Add(properties);
            }
            menu.ShowAt(button, e.GetPosition(button));
        };
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    static string DownloadsPath()
    {
        Guid id = new("374DE290-123F-4565-9164-39C4925E467B");
        int hr = SHGetKnownFolderPath(in id, 0x4000, 0, out var path);
        try { return hr < 0 ? "" : Marshal.PtrToStringUni(path) ?? ""; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool SHObjectProperties(nint owner, uint type, string path, string? page);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OpenAs
    {
        public string File;
        public string? Class;
        public uint Flags;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHOpenWithDialog(nint owner, ref OpenAs info);

    void MouseNavigation(object sender, PointerRoutedEventArgs e)
    {
        if (!CanNavigate) return;
        var buttons = e.GetCurrentPoint(Root).Properties;
        if (buttons.IsXButton1Pressed && Model.CanBack) Model.BackCommand.Execute(null);
        else if (buttons.IsXButton2Pressed && Model.CanForward) Model.ForwardCommand.Execute(null);
        else if (buttons.IsMiddleButtonPressed && Model.Idle && !Model.InBin && Row(e.OriginalSource) is { Folder: true } folder)
            FolderTabRequested?.Invoke(folder.Path);
        else return;
        e.Handled = true;
    }

    void SelectPath(string path)
    {
        var row = Model.Entries.FirstOrDefault(e => path.Equals(e.Path, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;
        Files.SelectedItem = row;
        Files.ScrollIntoView(row);
        FocusList();
    }

    string? propertyLocation;

    void CloseProperties()
    {
        if (PropertyHost.Child is PropertyPanel panel) panel.Stop();
        else if (PropertyHost.Child is VersionPanel versions) versions.Stop();
        else return;
        propertyLocation = null;
        PropertyHost.Visibility = Visibility.Collapsed;
        PropertyHost.Child = null;
    }

    internal async Task ShowVersions(Entry entry)
    {
        if (!IsLoaded || PlatformStore.Current is not { } store) return;
        CloseProperties();
        var location = Model.Current;
        try
        {
            var panel = new VersionPanel(store, entry);
            propertyLocation = location;
            panel.Dismissed += () => { CloseProperties(); FocusList(); };
            panel.Restored += async path =>
            {
                if (PropertyHost.Child != panel || Model.Current != location) return;
                CloseProperties();
                try
                {
                    if (Model.Searching || !string.Equals(location, Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase))
                    {
                        Model.Status = F("已恢复：{0}", path);
                        return;
                    }
                    await RefreshListing();
                    if (IsLoaded && Model.Current == location && !InUse && tabActive) SelectPath(path);
                }
                catch (Exception error) { Model.Error = error.Message; }
            };
            PropertyHost.Child = panel;
            PropertyHost.Visibility = Visibility.Visible;
            await panel.LoadAsync();
        }
        catch (Exception error) { CloseProperties(); Model.Error = error.Message; }
    }

    async void ShowProperties(Entry[] rows)
    {
        if (rows.Length == 0 || !IsLoaded) return;
        CloseProperties();
        try
        {
            var panel = new PropertyPanel(rows);
            propertyLocation = Model.Current;
            panel.Dismissed += () => { CloseProperties(); FocusList(); };
            panel.CopyRequested += () =>
            {
                try { CopyPaths(rows); }
                catch (Exception ex) { Model.Error = ex.Message; }
            };
            panel.AdvancedRequested += () =>
            {
                if (rows.Length == 1 && !SHObjectProperties(ownerHandle, 2, rows[0].Path, null))
                    Model.Error = T("无法显示此项目的系统属性。");
            };
            PropertyHost.Child = panel;
            PropertyHost.Visibility = Visibility.Visible;
            await panel.LoadAsync();
        }
        catch (Exception ex) { CloseProperties(); Model.Error = ex.Message; }
    }

    void CopyPaths() => CopyPaths(SelectedRows());

    void CopyPaths(Entry[] rows)
    {
        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, rows.Select(e => $"\"{e.Path}\"")));
        Clipboard.SetContent(package);
        Model.Status = F("已复制 {0} 个路径", rows.Length);
    }

    bool ExplorerShortcut(KeyRoutedEventArgs e)
    {
        bool ctrl = Down(VirtualKey.Control), shift = Down(VirtualKey.Shift), alt = Down(VirtualKey.Menu);
        Action? action = (ctrl, shift, alt, e.Key) switch
        {
            (false, false, true, VirtualKey.Enter) => () => ShowProperties(References()),
            (true, true, false, VirtualKey.Number2) => () => SetView(2),
            (true, true, false, VirtualKey.Number3) => () => SetView(1),
            (true, true, false, VirtualKey.Number6) => () => SetView(0),
            (true, true, false, VirtualKey.C) when listingRows.SelectionCount > 0 => CopyPaths,
            (true, false, false, VirtualKey.I) => InvertSelection,
            (true, false, false, VirtualKey.Z) => () => _ = ReplayEdit(false),
            (true, false, false, VirtualKey.Y) => () => _ = ReplayEdit(true),
            (false, false, false, VirtualKey.F4) => BeginEdit,
            (false, false, false, VirtualKey.Back) => () => Model.BackCommand.Execute(null),
            _ => null
        };
        if (action == null) return false;
        e.Handled = true;
        try { if (!e.KeyStatus.WasKeyDown) action(); }
        catch (Exception ex) { Model.Error = ex.Message; }
        return true;
    }

    async Task LocateTarget(string shortcut)
    {
        interacting = true;
        try
        {
            var target = await Task.Run(() => ShellLink.Target(shortcut));
            if (target == null) throw new IOException(T("此快捷方式没有文件系统目标。"));
            await Locate(new Entry(target, Path.GetDirectoryName(target) == null, ""));
        }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally { interacting = false; }
    }

    CancellationTokenSource? systemMenuRequest;

    bool CancelSystemMenu()
    {
        if (systemMenuRequest is not { IsCancellationRequested: false } request) return false;
        request.Cancel();
        return true;
    }

    async void ShowSystemMenu(Entry[] rows, bool extended)
    {
        if (InUse || !tabActive || systemMenuRequest != null || rows.Length == 0 || XamlRoot?.Content is not UIElement host) return;
        using var request = systemMenuRequest = new CancellationTokenSource();
        PointerEventHandler dismiss = (_, _) => request.Cancel();
        try
        {
            host.AddHandler(PointerPressedEvent, dismiss, true);
            var origin = Model.Current;
            string? command = null;
            await SystemMenu.ShowAsync(ownerHandle, rows.Select(row => row.Path).ToArray(), extended, verb => command = verb, request.Token);
            if (command == null || request.IsCancellationRequested || !IsLoaded || !tabActive || InUse || Model.Current != origin ||
                !SelectedRows().SequenceEqual(rows)) return;
            switch (command)
            {
                case "properties": ShowProperties(rows); break;
                case "delete": await InvokeAsync(ActionId.Delete); break;
                case "cut": await InvokeAsync(ActionId.Cut); break;
                case "copy": await InvokeAsync(ActionId.Copy); break;
                case "rename": await InvokeAsync(ActionId.Rename); break;
                case "paste": await PasteFiles(rows is [{ Folder: true } folder] ? folder.Path : origin); break;
                case "copyto": case "moveto": TransferToFolder(rows, command == "moveto"); break;
                case "undo": case "redo": await ReplayEdit(command == "redo"); break;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) System.Diagnostics.Trace.TraceWarning("系统菜单已取消：{0}", ex.Message);
            else Model.Error = ex.Message;
        }
        finally
        {
            systemMenuRequest = null;
            host.RemoveHandler(PointerPressedEvent, dismiss);
        }
    }

    void AddExplorerActions(MenuFlyout menu)
    {
        var rows = SelectedRows();
        var folder = Model.Current;
        void Item(string label, Action action, string shortcut = "", MenuFlyoutSubItem? group = null)
        {
            var item = new MenuFlyoutItem { Text = label, KeyboardAcceleratorTextOverride = shortcut };
            item.Click += (_, _) =>
            {
                if (InUse || Model.Current != folder) return;
                try { action(); }
                catch (Exception ex) { Model.Error = ex.Message; }
            };
            (group?.Items ?? menu.Items).Add(item);
        }

        if (rows.Length == 1)
        {
            var row = rows[0];
            Item(T("打开"), () => _ = Model.Open(row), "Enter");
            if (row.Folder)
            {
                Item(T("在新标签页中打开"), () => FolderTabRequested?.Invoke(row.Path));
                Item(T("在新窗口中打开"), () => MikaApplication.OpenWindow(row.Path));
            }
            else Item(T("打开方式…"), () =>
            {
                var info = new OpenAs { File = row.Path, Flags = 5 };
                int hr = SHOpenWithDialog(ownerHandle, ref info);
                if (hr != unchecked((int)0x800704C7)) Marshal.ThrowExceptionForHR(hr);
            });
            if (row.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                Item(T("打开目标所在位置"), () => _ = LocateTarget(row.Path));
            else
                Item(T("创建快捷方式…"), () => _ = CreateOutput(T("创建快捷方式"), ShellLink.Suggestion(row),
                    (name, _, _) => Task.FromResult(ShellLink.Create(row, name)), row.Location));
            if (Model.Searching) Item(T("打开所在文件夹"), () => _ = Locate(row with { Folder = false }));
            if (!row.Folder && row.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                Item(T("解压到新文件夹…"), () => _ = CreateOutput(T("解压到新文件夹"), Path.GetFileNameWithoutExtension(row.Name),
                    (name, token, progress) => ExplorerFiles.ExtractAsync(row.Path, name, token, progress), row.Location, true));
        }
        string? pin = rows.Length == 0 && !Model.Searching ? folder :
            rows.Length == 1 && rows[0].Folder ? rows[0].Path : null;
        if (pin != null && Path.IsPathFullyQualified(pin) && !Places.Children.OfType<Button>().Any(b =>
            pin.Equals((string)b.Tag, StringComparison.OrdinalIgnoreCase)))
            Item(IsPinned(pin) ? T("从快速访问取消固定") : T("固定到快速访问"), () => TogglePinRequested?.Invoke(pin));
        if (rows.Length == 0 && !Model.Searching)
        {
            AddGrouping(menu);
            Item(T("新建文件夹"), () => NewFolder(this, new RoutedEventArgs()), "Ctrl+Shift+N");
            Item(T("新建文本文档…"), () => _ = CreateOutput(T("新建文本文档"), T("新建文本文档") + ".txt",
                (name, _, _) => Task.FromResult(ExplorerFiles.CreateText(folder, name)), folder));
            Item(T("在此处打开 PowerShell"), () => Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
                { WorkingDirectory = folder, UseShellExecute = true }));
            menu.Items.Add(HiddenChoice());
        }
        if (rows.Length > 0)
        {
            var transfer = new MenuFlyoutSubItem { Text = T("复制或移动到") };
            Item(T("复制到文件夹…"), () => TransferToFolder(rows, false), group: transfer);
            Item(T("移动到文件夹…"), () => TransferToFolder(rows, true), group: transfer);
            menu.Items.Add(transfer);
        }
        if (rows.Length > 0 && !Model.Searching)
            Item(T("压缩为 ZIP…"), () => _ = CreateOutput(T("压缩为 ZIP"),
                (rows.Length == 1 ? rows[0].Name : T("压缩包")) + ".zip",
                (name, token, progress) => ExplorerFiles.CompressAsync(folder, name, rows, token, progress), folder, true));
        if (rows.Length > 0 && rows.All(row => row.Location == rows[0].Location))
            Item(T("显示系统菜单"), () =>
            {
                if (!menu.IsOpen)
                {
                    ShowSystemMenu(rows, false);
                    return;
                }
                menu.Closed += (_, _) => ShowSystemMenu(rows, false);
                menu.Hide();
            }, T("Shift+右键"));
        if (PendingEdit(false) is { } undo) Item(T("撤销") + " · " + undo.Label, () => _ = ReplayEdit(false), "Ctrl+Z");
        if (PendingEdit(true) is { } redo) Item(T("重做") + " · " + redo.Label, () => _ = ReplayEdit(true), "Ctrl+Y");
        var selection = new MenuFlyoutSubItem { Text = T("选择") };
        Item(T("全选"), Files.SelectAll, "Ctrl+A", selection);
        Item(T("反向选择"), InvertSelection, "Ctrl+I", selection);
        Item(T("取消选择"), () => ClearSelection(), group: selection);
        menu.Items.Add(selection);
        if (PlatformStore.Current != null && !Model.InBin && !Model.InComputer &&
            (rows.Length == 1 || rows.Length == 0 && !Model.Searching))
        {
            var target = rows.Length == 1 ? rows[0] : new Entry(folder, true, "");
            Item(T("文件版本…"), () => _ = ShowVersions(target));
        }
        Item(T("属性"), () => ShowProperties(rows.Length > 0 ? rows : [new(folder, true, "")]), "Alt+Enter");
        menu.Items.Add(new MenuFlyoutSeparator());
    }

    CancellationTokenSource? archiveRequest;

    void CancelArchive(object sender, RoutedEventArgs args)
    {
        if (archiveRequest == null) return;
        CancelZip.IsEnabled = false;
        Model.Status = T("正在取消并清理临时文件…");
        archiveRequest.Cancel();
    }

    async Task CreateOutput(string title, string suggestion,
        Func<string, CancellationToken, IProgress<ArchiveProgress>?, Task<string>> create,
        string folder, bool archive = false)
    {
        var glyph = suggestion.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? "\uE8A7" :
            archive ? (suggestion.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "\uE7B8" : "\uE8B7") :
            suggestion.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? "\uE8BC" : "\uE710";
        var prompt = await PromptCreate(glyph, suggestion);
        if (prompt == null) return;
        var name = prompt;
        interacting = true;
        try
        {
            string path = "";
            using var request = new CancellationTokenSource();
            if (!await Model.ModifyAsync(async () =>
            {
                IProgress<ArchiveProgress>? progress = null;
                if (archive)
                {
                    archiveRequest = request;
                    CancelZip.Visibility = Visibility.Visible;
                    CancelZip.IsEnabled = true;
                    Model.Status = title + " · " + name;
                    progress = new Progress<ArchiveProgress>(value =>
                    {
                        if (archiveRequest != request || request.IsCancellationRequested) return;
                        Model.Status = F("{0} · {1:N0} 项 · {2}", value.Verifying ? T("正在校验") : title,
                            value.Items, VolumeInfo.Format(value.Bytes));
                    });
                }
                try
                {
                    path = archive ? await create(name, request.Token, progress) :
                        await Task.Run(() => create(name, request.Token, null));
                }
                finally
                {
                    archiveRequest = null;
                    CancelZip.Visibility = Visibility.Collapsed;
                }
            }, request.Token)) return;
            if (Model.Current != folder) await Model.Navigate(folder);
            SelectPath(path);
        }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally { interacting = false; }
    }
}
