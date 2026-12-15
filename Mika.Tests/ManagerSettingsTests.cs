using Mika.Core;
using System.Text.Json;

namespace Mika.Tests;

public sealed class ManagerSettingsTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    string SettingsFile => Path.Combine(root.FullName, "Mika", "settings.json");
    public void Dispose() => root.Delete(true);

    [Fact]
    public void MissingSettingsStartAtComputer()
    {
        var value = ManagerSettings.Load(SettingsFile);
        Assert.Equal(ManagerTheme.System, value.Theme);
        Assert.Equal(StartFolder.Computer, value.Startup);
        Assert.Equal(Browser.Computer, value.StartPath());
        Assert.True(value.ShowSizeBars);
        Assert.Equal("current", value.TabPath("current"));
        Assert.False(File.Exists(SettingsFile));
    }

    [Fact]
    public void PinsSurviveReloadAndToggleByCanonicalPath()
    {
        var initial = new ManagerSettings(ManagerTheme.Dark);
        initial.ToggleFolder(root.FullName + Path.DirectorySeparatorChar).Save(SettingsFile);
        var loaded = ManagerSettings.Load(SettingsFile);
        Assert.Equal(root.FullName, Assert.Single(loaded.PinnedFolders!));
        Assert.Equal(initial, loaded.ToggleFolder(root.FullName.ToUpperInvariant()));
        Assert.Throws<IOException>(() => initial.ToggleFolder("relative"));
    }

    [Fact]
    public void ChoicesSurviveReloadAndReset()
    {
        var value = new ManagerSettings(ManagerTheme.Dark, StartFolder.Documents, true, AccentPalette.Sakura, ShowSizeBars: false);
        value.Save(SettingsFile);
        var loaded = ManagerSettings.Load(SettingsFile);
        Assert.Equal(value, loaded);
        Assert.Equal(loaded.StartPath(), loaded.TabPath("current"));
        new ManagerSettings().Save(SettingsFile);
        Assert.Equal(new ManagerSettings(), ManagerSettings.Load(SettingsFile));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(SettingsFile)!));
    }

    [Fact]
    public void PreviousSettingsKeepThemeAndUseOcean()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        File.WriteAllText(SettingsFile, """{"Theme":"Dark","Startup":"Desktop","NewTabAtStartup":true}""");
        Assert.Equal(new ManagerSettings(ManagerTheme.Dark, StartFolder.Desktop, true, AccentPalette.Ocean),
            ManagerSettings.Load(SettingsFile));
    }

    [Theory]
    [InlineData("""{"Palette":99}""")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"Theme":100}""")]
    [InlineData("""{"Startup":"Unknown"}""")]
    public void InvalidSettingsAreReportedWithoutOverwriting(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        File.WriteAllText(SettingsFile, json);
        Assert.Throws<JsonException>(() => ManagerSettings.Load(SettingsFile));
        Assert.Equal(json, File.ReadAllText(SettingsFile));
    }
}
