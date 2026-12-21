using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Mika.Core;
using Windows.Security.Credentials;
using System.Text.Json;

namespace Mika;

public sealed partial class MainWindow
{
    static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mika", "settings.json");
    ManagerSettings settings = new();
    string? loadWarning;
    bool settingsUnreadable;

    void LoadSettings()
    {
        try { settings = ManagerSettings.Load(SettingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            settingsUnreadable = true;
            loadWarning = T("无法读取设置。重新保存时会备份原文件。");
        }
        ApplyPalette(settings.Palette);
        ApplyTheme(Environment.GetCommandLineArgs().Contains("--dark") ? ManagerTheme.Dark : settings.Theme);
    }

    void TogglePinnedFolder(string path)
    {
        if (settingsUnreadable) { Warn(T("无法读取设置。重新保存时会备份原文件。")); return; }
        try
        {
            var next = settings.ToggleFolder(path);
            next.Save(SettingsPath);
            foreach (var window in MikaApplication.WindowsOpen)
            {
                window.settings = next;
                foreach (var tab in window.Tabs.TabItems.OfType<TabViewItem>())
                    if (tab.Tag is Session session)
                        foreach (var pane in session.Panes) pane.LoadPins(next.PinnedFolders);
            }
        }
        catch (Exception ex) { Warn(T("无法保存快速访问：") + ex.Message); }
    }

    void ApplyTheme(ManagerTheme theme) => Root.RequestedTheme = theme switch
    {
        ManagerTheme.Light => ElementTheme.Light,
        ManagerTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    void ApplyPalette(AccentPalette palette)
    {
        var (light, lightSelection, dark, darkSelection) = palette switch
        {
            AccentPalette.Bamboo => (0x1D6B52, 0xDDF4EA, 0x8DE2C0, 0x183B31),
            AccentPalette.Violet => (0x6648B5, 0xEFE9FF, 0xCBB4FF, 0x342B4A),
            AccentPalette.Sakura => (0xA63368, 0xFFE5EF, 0xFFA6CA, 0x4A2537),
            AccentPalette.Amber => (0x8A4B12, 0xFFEBD4, 0xFFC078, 0x47321D),
            _ => (0x0B6585, 0xDFF2F7, 0x7AD3E8, 0x173A46)
        };
        // Update shared brushes for both modes, leaving the high-contrast dictionary intact.
        Root.Resources.ThemeDictionaries["HighContrast"] = new ResourceDictionary();
        SetColors("Light", light, lightSelection);
        SetColors("Default", dark, darkSelection);

        void SetColors(string key, int accent, int selection)
        {
            var resources = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[key];
            Set("MikaBrand", accent);
            Set("MikaCheck", accent);
            Set("MikaActive", selection);
            Set("MikaOnBrand", key == "Default" ? 0x10161C : 0xFFFFFF);

            // WinUI resolves these control brushes separately from the system accent.
            var brand = (SolidColorBrush)resources["MikaBrand"];
            var onBrand = (SolidColorBrush)resources["MikaOnBrand"];
            var hover = new SolidColorBrush(brand.Color) { Opacity = .90 };
            var pressed = new SolidColorBrush(brand.Color) { Opacity = .80 };
            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var controls = new ResourceDictionary();
            foreach (var token in new[] { "AccentButtonBackground", "ToggleButtonBackgroundChecked",
                "ToggleSwitchFillOn", "ToggleSwitchStrokeOn", "RadioButtonOuterEllipseCheckedFill",
                "RadioButtonOuterEllipseCheckedStroke", "CheckBoxCheckBackgroundFillChecked",
                "CheckBoxCheckBackgroundStrokeChecked", "SliderThumbBackground" })
            {
                controls[token] = brand;
                controls[token + "PointerOver"] = hover;
                controls[token + "Pressed"] = pressed;
            }
            foreach (var token in new[] { "AccentButtonForeground", "ToggleButtonForegroundChecked" })
            {
                controls[token] = onBrand;
                controls[token + "PointerOver"] = onBrand;
                controls[token + "Pressed"] = onBrand;
            }
            controls["AccentFillColorDefaultBrush"] = brand;
            controls["AccentFillColorSecondaryBrush"] = hover;
            controls["AccentFillColorTertiaryBrush"] = pressed;
            controls["AccentTextFillColorPrimaryBrush"] = brand;
            controls["AccentTextFillColorSecondaryBrush"] = brand;
            controls["AccentTextFillColorTertiaryBrush"] = brand;
            controls["TextOnAccentFillColorPrimaryBrush"] = onBrand;
            controls["TextOnAccentFillColorSecondaryBrush"] = onBrand;
            controls["TextOnAccentFillColorDisabledBrush"] = onBrand;
            controls["TextControlBorderBrushFocused"] = brand;
            controls["TextControlElevationBorderFocusedBrush"] = brand;
            controls["FocusVisualPrimaryBrush"] = brand;
            controls["FocusVisualSecondaryBrush"] = transparent;

            var active = (SolidColorBrush)resources["MikaActive"];
            var muted = (SolidColorBrush)resources["MikaMuted"];
            var softHover = new SolidColorBrush(brand.Color) { Opacity = .14 };
            controls["TabViewBackground"] = transparent;
            controls["TabViewItemHeaderBackground"] = transparent;
            controls["TabViewItemHeaderBackgroundSelected"] = active;
            controls["TabViewItemHeaderBackgroundPointerOver"] = softHover;
            controls["TabViewItemHeaderBackgroundPressed"] = softHover;
            controls["TabViewItemHeaderBackgroundDisabled"] = transparent;
            controls["TabViewItemHeaderForeground"] = muted;
            controls["TabViewItemHeaderForegroundPointerOver"] = muted;
            controls["TabViewItemHeaderForegroundPressed"] = muted;
            controls["TabViewItemHeaderForegroundDisabled"] = muted;
            controls["TabViewItemHeaderForegroundSelected"] = brand;
            controls["TabViewItemIconForeground"] = muted;
            controls["TabViewItemIconForegroundPointerOver"] = muted;
            controls["TabViewItemIconForegroundPressed"] = muted;
            controls["TabViewItemIconForegroundSelected"] = brand;
            controls["TabViewItemSeparator"] = transparent;
            controls["TabViewItemHeaderCloseButtonForeground"] = muted;
            controls["TabViewItemHeaderSelectedCloseButtonForeground"] = muted;
            controls["TabViewItemHeaderPointerOverCloseButtonForeground"] = brand;
            controls["TabViewItemHeaderCloseButtonBackground"] = transparent;
            Root.Resources.ThemeDictionaries[key] = controls;

            void Set(string name, int rgb) => ((SolidColorBrush)resources[name]).Color =
                Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
    }

    void FillSettings(ManagerSettings value)
    {
        ApiKey.Password = "";
        ForgetKey.IsChecked = false;
        EngineChoice.ItemsSource ??= Enum.GetValues<QueryEngine>().Select(e => e == QueryEngine.Windows ?
            T("本机处理") : $"{CloudQuery.Provider(e)} · {CloudQuery.Model(e)}").ToArray();
        EngineChoice.SelectedIndex = (int)value.Engine;
        ConflictChoice.SelectedIndex = value.NameConflict switch { Conflict.Skip => 1, Conflict.Ask => 2, _ => 0 };
        ConcurrencyChoice.SelectedIndex = value.TransferConcurrency - 1;
        ConfirmRecycle.IsChecked = value.ConfirmRecycle;
        SizeBars.IsOn = value.ShowSizeBars;
        AutoSize.IsOn = value.AutoSize;
        Allocated.IsOn = value.Allocated;
        ThemeChoice.SelectedIndex = (int)value.Theme;
        PaletteChoice.SelectedIndex = (int)value.Palette;
        StartupChoice.SelectedIndex = (int)value.Startup;
        TabChoice.SelectedIndex = value.NewTabAtStartup ? 1 : 0;
    }

    void OpenSettings(object sender, RoutedEventArgs args)
    {
        if (showingTool || CurrentSession?.Busy == true) return;
        showingTool = true;
        UpdateSearchOrb();
        Gear.Visibility = BrowserHost.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Visible;
        SettingsScroll.ChangeView(null, 0, null, true);
        FillSettings(settings);
        RefreshExplorerMenu();
        if (!string.IsNullOrEmpty(loadWarning)) Warn(loadWarning);
        SettingsBack.Focus(FocusState.Programmatic);
    }

    void InstallExplorerMenu(object sender, RoutedEventArgs args) => RefreshExplorerMenu(true);
    void RemoveExplorerMenu(object sender, RoutedEventArgs args) => RefreshExplorerMenu(false);

    void RefreshExplorerMenu(bool? enable = null)
    {
        try
        {
            if (enable.HasValue) ExplorerIntegration.Apply(enable.Value);
            bool active = ExplorerIntegration.Enabled();
            InstallVerb.IsEnabled = !active;
            IntegrationStatus.Text = active ? T("已启用") :
                enable == false ? T("已移除") : T("未启用");
        }
        catch (Exception ex) { IntegrationStatus.Text = T("无法更新 Windows 菜单：") + ex.Message; }
    }

    void ResetSettings(object sender, RoutedEventArgs args) => FillSettings(new());

    void LeaveSettings(object sender, RoutedEventArgs args)
    {
        ApiKey.Password = "";
        SettingsPage.Visibility = Visibility.Collapsed;
        Gear.Visibility = BrowserHost.Visibility = Visibility.Visible;
        showingTool = false;
        UpdateSearchOrb();
        CurrentSession?.Active.FocusList();
    }

    const string KeyPrefix = "Mika.FileSearch/";
    static PasswordCredential? Credential(string provider)
    {
        var vault = new PasswordVault();
        try { return vault.Retrieve(KeyPrefix + provider, provider); }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070490)) { return null; }
    }

    internal static void SetAssistantKey(string provider,string? key)
    {
        if (!provider.StartsWith("Assistant/",StringComparison.Ordinal)) throw new ArgumentException(nameof(provider));
        var vault = new PasswordVault();
        if (key == null)
        {
            if (Credential(provider) is { } existing) vault.Remove(existing);
        }
        else if (!string.IsNullOrWhiteSpace(key)) vault.Add(new PasswordCredential(KeyPrefix + provider,provider,key));
        else throw new ArgumentException(T("请先输入密钥"));
    }

    internal static string ReadKey(string provider)
    {
        var credential = Credential(provider) ?? throw new InvalidOperationException(F("请在设置里填写 {0} 的 API Key。", provider));
        credential.RetrievePassword();
        return credential.Password;
    }

    void EngineChanged(object sender, SelectionChangedEventArgs args)
    {
        if (EngineChoice.SelectedIndex < 0) return;
        ApiKey.Password = "";
        ForgetKey.IsChecked = false;
        var engine = (QueryEngine)EngineChoice.SelectedIndex;
        bool local = engine == QueryEngine.Windows;
        ApiKey.Visibility = ForgetKey.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        EngineHint.Text = local ? T("无需密钥，不可用时使用规则模式。") :
            T("预览时发送查询文字，可能计费。密钥留空则沿用。") +
            (CloudQuery.Provider(engine) == "OpenCode Go" ? " " + T("OpenCode Go 面向编程代理。") : "");
    }

    void SaveSettings(object sender, RoutedEventArgs args)
    {
        if (EngineChoice.SelectedIndex < 0 || ThemeChoice.SelectedIndex < 0 || PaletteChoice.SelectedIndex < 0 ||
            StartupChoice.SelectedIndex < 0 || TabChoice.SelectedIndex < 0 || ConflictChoice.SelectedIndex < 0 ||
            ConcurrencyChoice.SelectedIndex < 0)
        {
            Warn(T("请先选择各项设置。"));
            return;
        }
        var next = settings with
        {
            Theme = (ManagerTheme)ThemeChoice.SelectedIndex,
            Startup = (StartFolder)StartupChoice.SelectedIndex,
            NewTabAtStartup = TabChoice.SelectedIndex == 1,
            Palette = (AccentPalette)PaletteChoice.SelectedIndex,
            Engine = (QueryEngine)EngineChoice.SelectedIndex,
            ShowSizeBars = SizeBars.IsOn, AutoSize = AutoSize.IsOn, Allocated = Allocated.IsOn,
            NameConflict = ConflictChoice.SelectedIndex switch { 1 => Conflict.Skip, 2 => Conflict.Ask, _ => Conflict.KeepBoth },
            TransferConcurrency = ConcurrencyChoice.SelectedIndex + 1,
            ConfirmRecycle = ConfirmRecycle.IsChecked == true
        };
        if (next.Engine != QueryEngine.Windows)
        {
            var provider = CloudQuery.Provider(next.Engine);
            try
            {
                var vault = new PasswordVault();
                if (ForgetKey.IsChecked == true)
                {
                    if (Credential(provider) is { } old) vault.Remove(old);
                    next = next with { Engine = QueryEngine.Windows };
                }
                else if (ApiKey.Password.Trim() is { Length: > 0 } key)
                {
                    if (key.Any(c => c < 33 || c > 126)) { Warn(T("密钥格式无效。")); return; }
                    vault.Add(new PasswordCredential(KeyPrefix + provider, provider, key));
                }
                else if (Credential(provider) == null) { Warn(T("请先填写 API Key。")); return; }
            }
            catch (Exception) { Warn(T("无法访问 Windows 凭据库")); return; }
        }
        try { next.Save(SettingsPath, preserveOriginal: settingsUnreadable); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Warn(T("无法保存设置，请检查权限和磁盘空间"));
            return;
        }
        foreach (var window in MikaApplication.WindowsOpen) window.ApplySettings(next);
        LeaveSettings(sender, args);
    }

    void SetQueueConcurrency(object sender, SelectionChangedEventArgs args)
    {
        int count = ParallelCount.SelectedIndex + 1;
        if (count == 0 || count == settings.TransferConcurrency) return;
        if (settingsUnreadable)
        {
            ParallelCount.SelectedIndex = settings.TransferConcurrency - 1;
            Warn(T("无法读取设置。重新保存时会备份原文件。"));
            return;
        }
        try
        {
            var next = settings with { TransferConcurrency = count };
            next.Save(SettingsPath);
            foreach (var window in MikaApplication.WindowsOpen)
            {
                window.settings = window.settings with { TransferConcurrency = count };
                window.ParallelCount.SelectedIndex = count - 1;
                window.ConcurrencyChoice.SelectedIndex = count - 1;
            }
            CurrentSession?.Active.SetConcurrency(count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ParallelCount.SelectedIndex = settings.TransferConcurrency - 1;
            Warn(T("无法保存设置，请检查权限和磁盘空间"));
        }
    }

    void ApplySettings(ManagerSettings next)
    {
        settings = next;
        settingsUnreadable = false;
        loadWarning = null;
        ParallelCount.SelectedIndex = next.TransferConcurrency - 1;
        CurrentSession?.Active.SetConcurrency(next.TransferConcurrency);
        ApplyPalette(next.Palette);
        ApplyTheme(next.Theme);
        foreach (var tab in Tabs.TabItems.OfType<TabViewItem>())
        {
            if (tab.Tag is not Session session) continue;
            foreach (var pane in session.Grid.Children.OfType<BrowserPane>()) pane.Configure(settings);
        }
    }
}
