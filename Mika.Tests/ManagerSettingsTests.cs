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
    [InlineData(Conflict.Ask)]
    [InlineData(Conflict.Skip)]
    [InlineData(Conflict.KeepBoth)]
    public void FilePoliciesSurviveSettingsRoundTrip(Conflict choice)
    {
        var value = new ManagerSettings { NameConflict = choice, ConfirmRecycle = true };
        value.Save(SettingsFile);
        Assert.Equal(value, ManagerSettings.Load(SettingsFile));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ChangingConcurrencyKeepsUnknownFields(int limit)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        File.WriteAllText(SettingsFile, """{"Theme":"Dark","Future":{"Mode":12},"Flags":[true,false]}""");
        var old = ManagerSettings.Load(SettingsFile);
        Assert.Equal(2, old.TransferConcurrency);
        (old with { TransferConcurrency = limit }).Save(SettingsFile);
        var saved = ManagerSettings.Load(SettingsFile);
        Assert.Equal(limit, saved.TransferConcurrency);
        Assert.Equal(ManagerTheme.Dark, saved.Theme);
        Assert.Equal(12, saved.Additional!["Future"].GetProperty("Mode").GetInt32());
        Assert.False(saved.Additional!["Flags"][1].GetBoolean());
    }

    [Fact]
    public void SavingDefaultsAfterReadFailureKeepsExactOriginalBytes()
    {
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        byte[] corrupt = [0xff, 0xfe, 0x7b, 0, 0x61, 0];
        File.WriteAllBytes(SettingsFile, corrupt);
        Assert.Throws<JsonException>(() => ManagerSettings.Load(SettingsFile));
        new ManagerSettings().Save(SettingsFile, preserveOriginal: true);
        Assert.Equal(new ManagerSettings(), ManagerSettings.Load(SettingsFile));
        var backup = Assert.Single(directory.GetFiles("settings.json.*.bak"));
        Assert.Equal(corrupt, File.ReadAllBytes(backup.FullName));
    }

    [Fact]
    public void InvalidPolicyCannotOverwriteWorkingSettings()
    {
        var value = new ManagerSettings { TransferConcurrency = 3 };
        value.Save(SettingsFile);
        Assert.Throws<JsonException>(() => (value with { TransferConcurrency = 0 }).Save(SettingsFile));
        Assert.Throws<JsonException>(() => (value with { NameConflict = Conflict.Replace }).Save(SettingsFile));
        Assert.Equal(value, ManagerSettings.Load(SettingsFile));
    }

    [Theory]
    [InlineData("""{"TransferConcurrency":0}""")]
    [InlineData("""{"TransferConcurrency":5}""")]
    [InlineData("""{"NameConflict":"Replace"}""")]
    [InlineData("""{"NameConflict":3}""")]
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
