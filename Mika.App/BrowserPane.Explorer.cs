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
                properties.Click += (_, _) => Properties(path);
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
        if (InUse) return;
        var buttons = e.GetCurrentPoint(Root).Properties;
        if (buttons.IsXButton1Pressed && Model.CanBack) Model.BackCommand.Execute(null);
        else if (buttons.IsXButton2Pressed && Model.CanForward) Model.ForwardCommand.Execute(null);
        else if (buttons.IsMiddleButtonPressed && !Model.InBin && Row(e.OriginalSource) is { Folder: true } folder)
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

    void Properties(string path)
    {
        if (!SHObjectProperties(ownerHandle, 2, path, null))
            Model.Error = T("无法显示此项目的系统属性。");
    }

    void CopyPaths()
    {
        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, Files.SelectedItems.Cast<Entry>().Select(e => $"\"{e.Path}\"")));
        Clipboard.SetContent(package);
        Model.Status = F("已复制 {0} 个路径", Files.SelectedItems.Count);
    }

    void InvertSelection()
    {
        var selected = Files.SelectedItems.Cast<Entry>().ToHashSet();
        SelectMatching(row => !selected.Contains(row));
    }

    void SelectMatching(Func<Entry, bool> include)
    {
        Files.SelectedItems.Clear();
        int start = 0;
        for (int i = 0; i <= Model.Entries.Length; i++)
        {
            if (i < Model.Entries.Length && include(Model.Entries[i])) continue;
            if (i > start) Files.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, (uint)(i - start)));
            start = i + 1;
        }
    }

    bool ExplorerShortcut(KeyRoutedEventArgs e)
    {
        bool ctrl = Down(VirtualKey.Control), shift = Down(VirtualKey.Shift), alt = Down(VirtualKey.Menu);
        Action? action = (ctrl, shift, alt, e.Key) switch
        {
            (false, false, true, VirtualKey.Enter) when Files.SelectedItems.Count <= 1 =>
                () => Properties((Files.SelectedItem as Entry)?.Path ?? Model.Current),
            (true, true, false, VirtualKey.Number2) => () => SetView(2),
            (true, true, false, VirtualKey.Number3) => () => SetView(1),
            (true, true, false, VirtualKey.Number6) => () => SetView(0),
            (true, true, false, VirtualKey.C) when Files.SelectedItems.Count > 0 => CopyPaths,
            (true, false, false, VirtualKey.I) => InvertSelection,
            (true, false, false, VirtualKey.Z) => () => _ = ReplayEdit(false),
            (true, false, false, VirtualKey.Y) => () => _ = ReplayEdit(true),
            (false, false, false, VirtualKey.F4) => BeginEdit,
            (false, false, false, VirtualKey.F3) => () => { FilterBox.Focus(FocusState.Keyboard); FilterBox.SelectAll(); },
            (false, true, false, VirtualKey.F10) => () => CreateMenu().ShowAt(More),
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

    bool systemMenuPending;
    async void ShowSystemMenu(Entry[] rows, bool extended)
    {
        if (InUse || systemMenuPending || rows.Length == 0) return;
        systemMenuPending = true;
        try
        {
            await SystemMenu.ShowAsync(ownerHandle, rows.Select(row => row.Path).ToArray(), extended);
        }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally { systemMenuPending = false; }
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
                Item(T("创建快捷方式…"), () => _ = CreateOutput(T("创建快捷方式"), row.Name + " - " + T("快捷方式") + ".lnk",
                    (name, _) => Task.FromResult(ShellLink.Create(row, name)), row.Location));
            if (Model.Searching) Item(T("打开所在文件夹"), () => _ = Locate(row with { Folder = false }));
            if (!row.Folder && row.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                Item(T("解压到新文件夹…"), () => _ = CreateOutput(T("解压到新文件夹"), Path.GetFileNameWithoutExtension(row.Name),
                    (name, token) => ExplorerFiles.ExtractAsync(row.Path, name, token), row.Location, true));
        }
        string? pin = rows.Length == 0 && !Model.Searching ? folder :
            rows.Length == 1 && rows[0].Folder ? rows[0].Path : null;
        if (pin != null && Path.IsPathFullyQualified(pin) && !Places.Children.OfType<Button>().Any(b =>
            pin.Equals((string)b.Tag, StringComparison.OrdinalIgnoreCase)))
            Item(IsPinned(pin) ? T("从快速访问取消固定") : T("固定到快速访问"), () => TogglePinRequested?.Invoke(pin));
        if (rows.Length == 0 && !Model.Searching)
        {
            Item(T("新建文件夹"), () => NewFolder(this, new RoutedEventArgs()), "Ctrl+Shift+N");
            Item(T("新建文本文档…"), () => _ = CreateOutput(T("新建文本文档"), T("新建文本文档") + ".txt",
                (name, _) => Task.FromResult(ExplorerFiles.CreateText(folder, name)), folder));
            Item(T("在此处打开 PowerShell"), () => Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
                { WorkingDirectory = folder, UseShellExecute = true }));
            menu.Items.Add(HiddenChoice());
        }
        if (rows.Length > 0)
        {
            var transfer = new MenuFlyoutSubItem { Text = T("复制或移动到") };
            Item(T("复制到文件夹…"), () => _ = TransferToFolder(rows, false), group: transfer);
            Item(T("移动到文件夹…"), () => _ = TransferToFolder(rows, true), group: transfer);
            menu.Items.Add(transfer);
        }
        if (rows.Length > 0 && !Model.Searching)
            Item(T("压缩为 ZIP…"), () => _ = CreateOutput(T("压缩为 ZIP"),
                (rows.Length == 1 ? rows[0].Name : T("压缩包")) + ".zip",
                (name, token) => ExplorerFiles.CompressAsync(folder, name, rows, token), folder, true));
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
        Item(T("取消选择"), () => Files.SelectedItems.Clear(), group: selection);
        menu.Items.Add(selection);
        if (rows.Length <= 1) Item(T("属性"), () => Properties(rows.FirstOrDefault()?.Path ?? folder), "Alt+Enter");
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

    async Task CreateOutput(string title, string suggestion, Func<string, CancellationToken, Task<string>> create,
        string folder, bool archive = false)
    {
        interacting = true;
        try
        {
            var input = new TextBox { Header = folder, Text = suggestion };
            input.Loaded += (_, _) =>
            {
                input.Focus(FocusState.Keyboard);
                input.Select(0, Path.GetFileNameWithoutExtension(suggestion).Length);
            };
            if (!await Confirm(title, input, T("确定"))) return;
            var name = input.Text;
            if (string.IsNullOrWhiteSpace(name)) throw new IOException(T("请输入名称。"));
            string path = "";
            using var request = new CancellationTokenSource();
            bool cancelled = false;
            if (archive)
            {
                archiveRequest = request;
                CancelZip.Visibility = Visibility.Visible;
                CancelZip.IsEnabled = true;
            }
            try
            {
                if (!await Model.ModifyAsync(async () =>
                {
                    if (archive) Model.Status = title + " · " + name;
                    try { path = await Task.Run(() => create(name, request.Token)); }
                    catch (OperationCanceledException) when (request.IsCancellationRequested) { cancelled = true; }
                })) return;
            }
            finally
            {
                archiveRequest = null;
                CancelZip.Visibility = Visibility.Collapsed;
            }
            if (cancelled) { Model.Status = T("操作已取消"); return; }
            if (Model.Current != folder) await Model.Navigate(folder);
            SelectPath(path);
        }
        catch (Exception ex) { Model.Error = ex.Message; }
        finally { interacting = false; }
    }
}
