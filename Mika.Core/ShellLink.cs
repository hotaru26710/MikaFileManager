using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mika.Core;

[SupportedOSPlatform("windows")]
public static class ShellLink
{
    static string UseLink(string path, Entry? row)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try
            {
                if (row == null) return link.TargetPath;
                link.TargetPath = row.Path;
                link.WorkingDirectory = row.Location;
                link.Save();
                return row.Path;
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    public static string Create(Entry row, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("快捷方式名称不能包含路径。");
        var destination = Path.Combine(row.Location, name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            ? name : name + ".lnk");
        var temp = Path.Combine(row.Location, Guid.NewGuid().ToString("N") + ".lnk");
        try
        {
            UseLink(temp, row);
            File.Move(temp, destination);
            return destination;
        }
        catch { File.Delete(temp); throw; }
    }

    public static string? Target(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
        var target = UseLink(path, null);
        return Path.IsPathFullyQualified(target) ? target : null;
    }
}
