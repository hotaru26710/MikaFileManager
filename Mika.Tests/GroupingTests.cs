using System.Globalization;
using System.Text.Json;
using Mika.Core;
using static Mika.Core.UiText;

namespace Mika.Tests;

public sealed class GroupingTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mika-groups-");
    readonly Browser browser = new(new());

    public void Dispose() => root.Delete(true);

    async Task Populate()
    {
        root.CreateSubdirectory("notes");
        foreach (var name in new[] { "a2.txt", "a10.txt", "b2.log", "b3.log", "a1.zip", "a11.zip" })
            File.WriteAllText(Path.Combine(root.FullName, name), name);
        await browser.Navigate(root.FullName);
        Assert.Empty(browser.Error);
    }

    [Fact]
    public async Task GroupingIsOptionalAndKeepsSortWhenFiltersRemoveTheFirstRow()
    {
        await Populate();
        var original = browser.Entries;
        Assert.Null(browser.GroupColumn);
        Assert.DoesNotContain(original, row => row.HasGroupLabel);
        await browser.GroupAsync("Kind");
        Assert.True(browser.Grouped);
        Assert.Equal(3, browser.Entries.Count(row => row.HasGroupLabel));
        Assert.True(browser.Entries[0].Folder);
        Assert.Equal(new[] { "a2.txt", "a10.txt", "b2.log", "b3.log" },
            browser.Entries.Where(row => row.Kind == "文本文档").Select(row => row.Name));
        Assert.False(browser.Reorder([browser.Entries[1]], 0));
        browser.Filter = "b";
        Assert.Equal(2, browser.Entries.Length);
        Assert.Equal(browser.Entries[0].DisplayKind, browser.Entries[0].GroupLabel);
        Assert.False(browser.Entries[1].HasGroupLabel);
        await browser.SortAsync("Name");
        Assert.Equal("b3.log", browser.Entries[0].Name);
        Assert.True(browser.Entries[0].HasGroupLabel);
        browser.Filter = "missing";
        Assert.Empty(browser.Entries);
        browser.Filter = "";
        browser.SetConditions(false, 0, null);
        Assert.Equal(2, browser.Entries.Count(row => row.HasGroupLabel));
        browser.SetConditions(null, null, null);
        await browser.SortAsync("Name");
        await browser.GroupAsync(null);
        Assert.Same(original[0], browser.Entries[0]);
        Assert.Equal(original, browser.Entries);
        Assert.False(browser.Grouped);
    }

    [Fact]
    public async Task GroupingSurvivesRefreshUsageAndWorkspaceButDoesNotLeakToOtherViews()
    {
        await Populate();
        await browser.GroupAsync("Size");
        var folder = Assert.Single(browser.Folders);
        browser.SetUsage(new() { [folder.Path] = folder with { Bytes = 256L << 20 } });
        Assert.Equal(T("文件夹"), browser.Entries[0].GroupLabel);
        Assert.Equal(256L << 20, browser.Entries[0].Bytes);
        browser.SetDetailsView(false);
        Assert.False(browser.Grouped);
        Assert.DoesNotContain(browser.Entries, row => row.HasGroupLabel);
        await browser.GroupAsync("Kind");
        Assert.Equal("Size", browser.GroupColumn);
        browser.SetDetailsView(true);
        Assert.True(browser.Grouped);
        await browser.SortAsync("Size");
        File.WriteAllBytes(Path.Combine(root.FullName, "empty"), []);
        await browser.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("0 B", browser.Entries[^1].GroupLabel);
        var state = JsonSerializer.Deserialize<NavigationState>(JsonSerializer.Serialize(browser.Snapshot()))!;
        var other = new Browser(new());
        await other.Restore(state);
        Assert.Equal(browser.Entries, other.Entries);
        Assert.Equal("Size", other.GroupColumn);
        await other.Navigate(Browser.Computer);
        Assert.False(other.Grouped);
        await other.BackCommand.ExecuteAsync(null);
        Assert.True(other.Grouped);
        other.ShowResults([new("result", false, "")]);
        Assert.False(other.Grouped);
        await other.GroupAsync("Kind");
        Assert.Equal("Size", other.GroupColumn);
        Assert.False(Assert.Single(other.Entries).HasGroupLabel);
        other.Filter = "empty";
        Assert.Equal("0 B", Assert.Single(other.Entries).GroupLabel);
        await other.Restore(state with { GroupColumn = "Unsupported" });
        Assert.Null(other.GroupColumn);
        Assert.DoesNotContain(other.Entries, row => row.HasGroupLabel);
        await other.GroupAsync("Date");
        await other.Restore(state with { Path = Path.Combine(root.FullName, "absent") });
        Assert.NotEmpty(other.Error);
        Assert.Equal("Date", other.GroupColumn);
        Assert.True(other.Grouped);
    }

    [Fact]
    public void KindLookupAgreesWithVisibleTypesIncludingNamedFilesAndUnknownExtensions()
    {
        var lookup = new Entry.KindNames();
        string[] names = ["readme", "Makefile", "Dockerfile", "notes.txt", "CMakeLists.TXT", "notes.TXT",
            "GNUMAKEFILE", "a.mika", "b.MIKA", "无后缀", ".env", "a.中文", "a.jpg", "a.py", "a.PY"];
        Entry[] rows = [.. names.Concat(Enumerable.Range(0, 300).Select(i => $"name.new{i}"))
            .Select(name => new Entry(name, false, "")), new("folder.txt", true, ""),
            new("renamed.txt", false, "") { OriginalPath = "script.cs" }];
        foreach (var row in rows.Concat(rows.Reverse()))
            Assert.Equal(row.DisplayKind, lookup.For(row));
    }

    [Fact]
    public void SizeHasUnambiguousThresholdsAndSeparateFolders()
    {
        long?[] sizes = [null, 0, 1, (1L << 20) - 1, 1L << 20, (128L << 20) - 1, 128L << 20, (1L << 30) - 1, 1L << 30];
        Entry[] rows = [.. sizes.Select((size, i) => new Entry(i.ToString(), false, "", Bytes: size)),
            new("folder", true, "", Bytes: 3L << 30)];
        var result = Browser.BuildGroups(rows, "Size", DateTime.Today);
        Assert.Equal(new[] { "folder", "8", "6", "7", "4", "5", "2", "3", "1", "0" },
            result.Select(e => e.Name));
        Assert.Equal(new[] { T("文件夹"), "≥ 1 GiB", "128 MiB – < 1 GiB", "1 MiB – < 128 MiB", "< 1 MiB", "0 B", T("未知") },
            result.Where(e => e.HasGroupLabel).Select(e => e.GroupLabel));
    }

    [Theory]
    [InlineData("en-US", 21)]
    [InlineData("es-ES", 22)]
    public void DateUsesLocalWeekAndPrioritizesYesterday(string culture, int firstDay)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var today = new DateTime(2026, 6, 26);
            Entry Row(int day) => new(day.ToString(), false, "", today.AddDays(day - 26).AddHours(23));
            Entry[] rows = [new("unknown", false, ""), Row(0), Row(1), Row(firstDay - 1), Row(firstDay), Row(25), Row(26), Row(27)];
            var result = Browser.BuildGroups(rows, "Date", today);
            Assert.Equal(new[] { "未来", "今天", "昨天", "本周", "上周", "本月", "更早", "未知" }.Select(T),
                result.Select(e => e.GroupLabel));
            Assert.Equal(T("昨天"), Browser.BuildGroups([Row(firstDay - 1)], "Date", new(2026, 6, firstDay))[0].GroupLabel);
            Assert.Equal(T("昨天"), Browser.BuildGroups([new("year", false, "", new DateTime(2025, 12, 31))],
                "Date", new(2026, 1, 1))[0].GroupLabel);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }
}
