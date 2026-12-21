using static Mika.Core.UiText;
using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Mika.Core;

[SupportedOSPlatform("windows")]
public static class ExplorerIntegration
{
    const string marker = "Mika.FileManager.Open.v1";
    const string verb = @"\shell\Mika.FileManager";
    static readonly string[] locations = ["Directory", @"Directory\Background", "Drive"];

    public static bool Enabled()
    {
        using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes");
        return classes != null && IsCurrent(classes, Environment.ProcessPath!);
    }

    public static void Apply(bool enable)
    {
        using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
        Configure(classes, Environment.ProcessPath!, enable);
    }

    static string Command(string exe, string location)
    {
        // Append a dot component so quoting a drive root never escapes the final quote.
        var path = location == @"Directory\Background" ? "%V" : "%1";
        return $"\"{exe}\" --open-folder \"{path}\\.\"";
    }

    internal static bool IsCurrent(RegistryKey classes, string exe)
    {
        foreach (var location in locations)
        {
            using var key = classes.OpenSubKey(location + verb);
            using var command = key?.OpenSubKey("command");
            if (key?.GetValue("Owner") as string != marker ||
                command?.GetValue(null) as string != Command(exe, location)) return false;
        }
        return true;
    }

    internal static void Configure(RegistryKey classes, string exe, bool enable, RegistryOptions options = RegistryOptions.None)
    {
        if (!Path.IsPathFullyQualified(exe) || exe.Contains('"')) throw new IOException("程序路径无效。");
        foreach (var location in locations)
        {
            using var existing = classes.OpenSubKey(location + verb);
            if (existing != null && existing.GetValue("Owner") as string != marker)
                throw new IOException(T("同名菜单项不是由 Mika 创建，已停止修改。"));
        }
        foreach (var location in locations)
        {
            var path = location + verb;
            if (!enable)
            {
                using var existing = classes.OpenSubKey(path);
                if (existing?.GetValue("Owner") as string == marker)
                {
                    classes.DeleteSubKey(path + @"\command", false);
                    classes.DeleteSubKey(path, false);
                }
                continue;
            }
            using var key = classes.CreateSubKey(path, true, options);
            key.SetValue("Owner", marker);
            key.SetValue(null, T("用 Mika 打开"));
            key.SetValue("Icon", $"\"{exe}\",0");
            using var command = key.CreateSubKey("command", true, options);
            command.SetValue(null, Command(exe, location));
        }
    }
}
