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

    void LoadSettings()
    {
        try { settings = ManagerSettings.Load(SettingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            loadWarning = "无法读取原设置，已使用默认值。保存将替换原设置。";
        }
        ApplyPalette(settings.Palette);
        ApplyTheme(Environment.GetCommandLineArgs().Contains("--dark") ? ManagerTheme.Dark : settings.Theme);
    }

    void ApplyTheme(ManagerTheme theme) => Root.RequestedTheme = theme switch
    {
        ManagerTheme.Light => ElementTheme.Light,
        ManagerTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    static void ApplyPalette(AccentPalette palette)
    {
        var (light, lightSelection, dark, darkSelection) = palette switch
        {
            AccentPalette.Bamboo => (0x00684B, 0xD8F3E7, 0x71E2BB, 0x164737),
            AccentPalette.Violet => (0x6940AC, 0xEEE4FF, 0xCEADFF, 0x443060),
            AccentPalette.Sakura => (0xA42A60, 0xFFE2ED, 0xFFA8CD, 0x59273E),
            AccentPalette.Amber => (0x8A4B00, 0xFFEBCF, 0xFFC477, 0x513919),
            _ => (0x0067B8, 0xDCEBFA, 0x7DC6FF, 0x274260)
        };
        // Update shared brushes for both modes, leaving the high-contrast dictionary intact.
        SetColors("Light", light, lightSelection);
        SetColors("Default", dark, darkSelection);

        static void SetColors(string key, int accent, int selection)
        {
            var resources = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[key];
            Set("MikaBrand", accent);
            Set("MikaCheck", accent);
            Set("MikaActive", selection);
            void Set(string name, int rgb) => ((SolidColorBrush)resources[name]).Color =
                Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
    }

    void FillSettings(ManagerSettings value)
    {
        ApiKey.Password = "";
        ForgetKey.IsChecked = false;
        EngineChoice.ItemsSource ??= Enum.GetValues<QueryEngine>().Select(e => e == QueryEngine.Windows ?
            "内置 · Windows 本机 AI（免密钥）" : $"{CloudQuery.Provider(e)} · {CloudQuery.Model(e)}").ToArray();
        EngineChoice.SelectedIndex = (int)value.Engine;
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
        Gear.Visibility = Tabs.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Visible;
        SettingsPage.ChangeView(null, 0, null, true);
        FillSettings(settings);
        SettingsNotice.Text = loadWarning ?? "保存后立即应用外观，返回或取消会放弃更改。";
        SettingsBack.Focus(FocusState.Programmatic);
    }

    void ResetSettings(object sender, RoutedEventArgs args) => FillSettings(new());

    void LeaveSettings(object sender, RoutedEventArgs args)
    {
        ApiKey.Password = "";
        SettingsPage.Visibility = Visibility.Collapsed;
        Gear.Visibility = Tabs.Visibility = Visibility.Visible;
        showingTool = false;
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
        else throw new ArgumentException("请先输入密钥");
    }

    internal static string ReadKey(string provider)
    {
        var credential = Credential(provider) ?? throw new InvalidOperationException($"请在设置里填写 {provider} 的 API Key。");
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
        EngineHint.Text = local ? "需要 Windows 本机模型已就绪。不可用时使用规则模式（非 AI），不联网。" :
            "仅在主动预览时发送输入的查询文字，可能计费。不会附带文件列表或内容。密钥留空保留原值。" +
            (CloudQuery.Provider(engine) == "OpenCode Go" ? " OpenCode Go 面向编程代理，请先确认套餐适用范围。" : "");
    }

    void SaveSettings(object sender, RoutedEventArgs args)
    {
        if (EngineChoice.SelectedIndex < 0 || ThemeChoice.SelectedIndex < 0 || PaletteChoice.SelectedIndex < 0 ||
            StartupChoice.SelectedIndex < 0 || TabChoice.SelectedIndex < 0)
        {
            SettingsNotice.Text = "请先选择各项设置。";
            return;
        }
        var next = new ManagerSettings((ManagerTheme)ThemeChoice.SelectedIndex,
            (StartFolder)StartupChoice.SelectedIndex, TabChoice.SelectedIndex == 1,
            (AccentPalette)PaletteChoice.SelectedIndex, (QueryEngine)EngineChoice.SelectedIndex, SizeBars.IsOn, AutoSize.IsOn, Allocated.IsOn);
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
                    if (key.Any(c => c < 33 || c > 126)) { SettingsNotice.Text = "密钥格式无效。"; return; }
                    vault.Add(new PasswordCredential(KeyPrefix + provider, provider, key));
                }
                else if (Credential(provider) == null) { SettingsNotice.Text = "请先填写 API Key。"; return; }
            }
            catch (Exception) { SettingsNotice.Text = "无法访问 Windows 凭据库，请检查密钥或改用本机模式。"; return; }
        }
        try { next.Save(SettingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SettingsNotice.Text = "无法保存设置，请检查本地应用数据目录的写入权限和剩余空间。";
            return;
        }
        settings = next;
        loadWarning = null;
        ApplyPalette(next.Palette);
        ApplyTheme(next.Theme);
        foreach (var tab in Tabs.TabItems.OfType<TabViewItem>())
        {
            if (tab.Tag is not Session session) continue;
            foreach (var pane in session.Grid.Children.OfType<BrowserPane>()) pane.Configure(settings);
        }
        LeaveSettings(sender, args);
    }
}
