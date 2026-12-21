using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mika.Core;

[JsonConverter(typeof(JsonStringEnumConverter<ManagerTheme>))]
public enum ManagerTheme { System, Light, Dark }

[JsonConverter(typeof(JsonStringEnumConverter<StartFolder>))]
public enum StartFolder { Home, Desktop, Documents, Pictures, Computer }

[JsonConverter(typeof(JsonStringEnumConverter<AccentPalette>))]
public enum AccentPalette { Ocean, Bamboo, Violet, Sakura, Amber }

public sealed record ManagerSettings(ManagerTheme Theme = ManagerTheme.System,
    StartFolder Startup = StartFolder.Computer, bool NewTabAtStartup = false,
    AccentPalette Palette = AccentPalette.Ocean, QueryEngine Engine = QueryEngine.Windows,
    bool ShowSizeBars = true, bool AutoSize = false, bool Allocated = false)
{
    [JsonConverter(typeof(JsonStringEnumConverter<Conflict>))]
    public Conflict NameConflict { get; init; } = Conflict.KeepBoth;
    public bool ConfirmRecycle { get; init; }
    public int TransferConcurrency { get; init; } = 2;
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Additional { get; init; }
    public string[]? PinnedFolders { get; init; }

    public ManagerSettings ToggleFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("请选择具体的文件夹。");
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var pins = (PinnedFolders ?? []).ToList();
        if (pins.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase)) == 0)
            pins.Add(path);
        return this with { PinnedFolders = pins.Count == 0 ? null : pins.ToArray() };
    }

    public string StartPath()
    {
        if (Startup == StartFolder.Computer) return Browser.Computer;
        var folder = Startup switch
        {
            StartFolder.Desktop => Environment.SpecialFolder.DesktopDirectory,
            StartFolder.Documents => Environment.SpecialFolder.MyDocuments,
            StartFolder.Pictures => Environment.SpecialFolder.MyPictures,
            _ => Environment.SpecialFolder.UserProfile
        };
        var path = Environment.GetFolderPath(folder);
        return path.Length > 0 ? path : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public string TabPath(string current) => NewTabAtStartup ? StartPath() : current;

    public static ManagerSettings Load(string path)
    {
        try
        {
            var value = JsonSerializer.Deserialize<ManagerSettings>(File.ReadAllText(path));
            if (value == null || value.TransferConcurrency is < 1 or > 4 || value.NameConflict is not (Conflict.KeepBoth or Conflict.Skip or Conflict.Ask) ||
                value.PinnedFolders?.Any(p => string.IsNullOrWhiteSpace(p) ||
                    !Path.IsPathFullyQualified(p) || p.Contains('\0')) == true || !Enum.IsDefined(value.Theme) || !Enum.IsDefined(value.Startup) ||
                !Enum.IsDefined(value.Palette) || !Enum.IsDefined(value.Engine))
                throw new JsonException("设置值无效");
            return value;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(string path, bool preserveOriginal = false)
    {
        if (TransferConcurrency is < 1 or > 4 || NameConflict is not (Conflict.KeepBoth or Conflict.Skip or Conflict.Ask))
            throw new JsonException("设置值无效");
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        string temp = Path.Combine(folder, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream) JsonSerializer.Serialize(stream, this);
            if (preserveOriginal && File.Exists(path))
                File.Replace(temp, path, path + $".{Guid.NewGuid():N}.bak");
            else File.Move(temp, path, !preserveOriginal);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
