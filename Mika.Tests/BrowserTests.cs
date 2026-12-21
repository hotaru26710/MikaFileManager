using Mika.Core;
using Microsoft.Data.Sqlite;

namespace Mika.Tests;

public class BrowserTests
{
    [Fact]
    public async Task RefreshReappliesLiveFilterAndSortWithoutAddingHistory()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string Item(string file) => Path.Combine(root.FullName, file);
            File.WriteAllText(Item("report1"), "ab");
            File.WriteAllText(Item("report2"), "a");
            File.WriteAllText(Item("other"), "abc");
            var browser = new Browser(new());
            await browser.Navigate(root.FullName);
            browser.Filter = "report";
            browser.SetConditions(false, 2, DateTime.Today.AddDays(-1));
            await browser.SortAsync("Size");
            Assert.Single(browser.Entries);
            File.WriteAllText(Item("report3"), "abcd");
            await browser.RefreshCommand.ExecuteAsync(null);
            Assert.Equal("report", browser.Filter);
            Assert.False(browser.FoldersOnly);
            Assert.Equal(2, browser.MinimumBytes);
            Assert.NotNull(browser.ModifiedSince);
            Assert.False(browser.CanBack || browser.CanForward);
            Assert.Equal(new[] { "report3", "report1" }, browser.Entries.Select(row => row.Name));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RepeatedVisitsRetainIndependentFiltersAndPositions()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var first = root.CreateSubdirectory("first").FullName;
            var second = root.CreateSubdirectory("second").FullName;
            var browser = new Browser(new());
            var restored = new List<string?>();
            int captured = 0;
            browser.CapturePosition = remember => new((++captured).ToString(), []);
            browser.RestorePosition += position => restored.Add(position.Top);
            await browser.Navigate(first);
            browser.Filter = "earlier";
            browser.SetConditions(true, null, null);
            await browser.Navigate(second);
            Assert.Empty(browser.Filter);
            browser.Filter = "second";
            await browser.Navigate(first);
            browser.Filter = "later";
            await browser.Navigate(Path.Combine(first, "absent"));
            Assert.NotEmpty(browser.Error);
            Assert.Equal(2, captured);
            await browser.JumpHistory(true, 1, first);
            Assert.Equal("earlier", browser.Filter);
            Assert.True(browser.FoldersOnly);
            await browser.ForwardCommand.ExecuteAsync(null);
            Assert.Equal("second", browser.Filter);
            Assert.False(browser.HasConditions);
            await browser.ForwardCommand.ExecuteAsync(null);
            Assert.Equal("later", browser.Filter);
            Assert.Equal(new[] { "1", "2", "3" }, restored);
            Assert.Equal(new[] { second, first }, browser.Snapshot().Back);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RefreshLeavesSearchAndDoesNotReselectResultsInTheFolder()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var browser = new Browser(new());
            await browser.Navigate(root.FullName);
            browser.Filter = "term";
            browser.ShowResults([new Entry("term", false, "")]);
            browser.CapturePosition = _ => throw new Exception("search is not a folder view");
            await browser.RefreshCommand.ExecuteAsync(null);
            Assert.False(browser.Searching);
            Assert.Empty(browser.Filter);
            Assert.Empty(browser.Entries);
            Assert.Empty(browser.Error);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task NumericNameOrderIsSharedByNavigationSortFilterAndRefresh()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (string n in new[] { "1", "10", "2", "100", "11" })
            {
                root.CreateSubdirectory($"Folder {n}");
                File.WriteAllText(Path.Combine(root.FullName, $"image{n}.txt"), "");
            }
            var browser = new Browser(new());
            await browser.Navigate(root.FullName);
            string[] folders = ["Folder 1", "Folder 2", "Folder 10", "Folder 11", "Folder 100"];
            string[] files = ["image1.txt", "image2.txt", "image10.txt", "image11.txt", "image100.txt"];
            Assert.Equal(folders.Concat(files), browser.Entries.Select(e => e.Name));
            browser.Filter = "image";
            Assert.Equal(files, browser.Entries.Select(e => e.Name));
            await browser.SortAsync("Name");
            Assert.Equal(files.Reverse(), browser.Entries.Select(e => e.Name));
            browser.Filter = "";
            await browser.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(folders.Reverse().Concat(files.Reverse()), browser.Entries.Select(e => e.Name));
            await browser.SortAsync("Size");
            Assert.Equal(folders.Concat(files), browser.Entries.Select(e => e.Name));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DirectoryReadMatchesStableNameSortForMixedScriptsAndTypes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (string name in new[] { "z", "测试", "a", "ä", "a-1", "b", "ß" })
            {
                root.CreateSubdirectory(name);
                File.WriteAllText(Path.Combine(root.FullName, name + ".txt"), name);
            }
            var expected = root.EnumerateFileSystemInfos().OrderByDescending(i => i is DirectoryInfo)
                .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).Select(i => i.Name).ToArray();
            var browser = new Browser(new());
            await browser.Navigate(root.FullName);
            Assert.Equal(expected, browser.Entries.Select(e => e.Name));
            Assert.Equal(1d, browser.Entries.Sum(browser.SizeShare), 8);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task BackgroundSortKeepsDirectoryOrderAcrossFiltersUsageAndRefresh()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var a = root.CreateSubdirectory("a").FullName;
            var b = root.CreateSubdirectory("b").FullName;
            File.WriteAllText(Path.Combine(root.FullName, "first.txt"), "a");
            File.WriteAllText(Path.Combine(root.FullName, "last.txt"), "abcd");
            var browser = new Browser(new());
            await browser.Navigate(root.FullName);
            browser.Filter = ".txt";
            await browser.SortAsync("Size");
            Assert.Equal(["last.txt", "first.txt"], browser.Entries.Select(e => e.Name));
            browser.Filter = "";
            browser.SetUsage(new() { [a] = new(a, true, "", Bytes: 1), [b] = new(b, true, "", Bytes: 2) });
            var snapshot = browser.Entries;
            Assert.Equal(["b", "a", "last.txt", "first.txt"], snapshot.Select(e => e.Name));
            browser.Filter = "first";
            Assert.Single(browser.Entries);
            browser.Filter = "";
            Assert.Same(snapshot, browser.Entries);
            await browser.SortAsync("Size");
            await browser.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(["a", "b", "first.txt", "last.txt"], browser.Entries.Select(e => e.Name));
            browser.ShowResults([snapshot[0], snapshot[1]]);
            await browser.SortAsync("Name");
            Assert.Equal(["a", "b"], browser.Entries.Select(e => e.Name));
            browser.Filter = "txt";
            Assert.Equal(["first.txt", "last.txt"], browser.Entries.Select(e => e.Name));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DirectoryRecordsIncludeHiddenMetadataAndFilterOnlyTheLeaf()
    {
        var root = Directory.CreateTempSubdirectory("ParentOnly");
        try
        {
            var path = Path.Combine(root.FullName, "混合.Text");
            File.WriteAllBytes(path, [1, 2, 3]);
            if (OperatingSystem.IsWindows()) File.SetAttributes(path, FileAttributes.Hidden);
            root.CreateSubdirectory("folder");
            var browser = new Browser(new());
            await browser.Navigate(root.FullName);
            Assert.Equal(2, browser.Entries.Length);
            Assert.True(browser.Entries[0].Folder);
            Assert.Null(browser.Entries[0].Bytes);
            browser.Filter = "ParentOnly";
            Assert.Empty(browser.Entries);
            browser.Filter = "合.TEX";
            var file = Assert.Single(browser.Entries);
            Assert.Equal(path, file.Path);
            Assert.Equal(3L, file.Bytes);
            Assert.Equal(File.GetLastWriteTime(path), file.Modified);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task HeadersToggleWithinFolderAndFileGroups()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            root.CreateSubdirectory("z");
            var a = Path.Combine(root.FullName, "a.txt");
            var b = Path.Combine(root.FullName, "b.pdf");
            File.WriteAllText(a, "123");
            File.WriteAllText(b, "1");
            File.SetLastWriteTime(a, DateTime.Today.AddDays(-2));
            var browser = new Browser(new VolumeIndex());
            await browser.Navigate(root.FullName);
            foreach (var column in new[] { "Name", "Size", "Date", "Kind" })
            {
                browser.Sort(column);
                Assert.True(browser.Entries[0].Folder);
                var first = browser.Entries[1];
                var second = browser.Entries[2];
                if (column == "Size") Assert.Equal(3, first.Bytes);
                if (column == "Date") Assert.Equal(b, first.Path);
                if (column == "Kind") Assert.True(StringComparer.CurrentCultureIgnoreCase.Compare(first.Kind, second.Kind) < 0);
                browser.Sort(column);
                Assert.True(browser.Entries[0].Folder);
                Assert.Equal(second, browser.Entries[1]);
                Assert.Equal(first, browser.Entries[2]);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DirectoryConditionsCanBeRemovedIndependentlyWithoutRetyping()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var nested = temp.CreateSubdirectory("nested");
            File.WriteAllText(Path.Combine(nested.FullName, "report.txt"), "nested");
            for (int i = 0; i < 200; i++)
                File.WriteAllBytes(Path.Combine(temp.FullName, $"report-{i}.txt"), new byte[i]);
            var browser = new Browser(new VolumeIndex());
            await browser.Navigate(temp.FullName);
            browser.Filter = "report";
            Assert.Equal(200, browser.Entries.Length);
            browser.SetConditions(false, 150, DateTime.Now.AddDays(-7));
            Assert.Equal(50, browser.Entries.Length);
            browser.SetConditions(false, null, browser.ModifiedSince);
            Assert.Equal(200, browser.Entries.Length);
            browser.SetConditions(true, null, null);
            Assert.Empty(browser.Entries);
            browser.SetConditions(null, null, null);
            Assert.Equal("report", browser.Filter);
            Assert.Equal(200, browser.Entries.Length);
            await browser.Navigate(nested.FullName);
            Assert.Single(browser.Entries);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task SizeSharesUseAllDirectFilesEvenWhenFilteredOrReordered()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var child = temp.CreateSubdirectory("child");
            File.WriteAllBytes(Path.Combine(child.FullName, "nested"), new byte[500]);
            File.WriteAllBytes(Path.Combine(temp.FullName, "small"), new byte[25]);
            File.WriteAllBytes(Path.Combine(temp.FullName, "large"), new byte[75]);
            File.WriteAllBytes(Path.Combine(temp.FullName, "empty"), []);
            var browser = new Browser(new VolumeIndex());
            await browser.Navigate(temp.FullName);
            Assert.Equal(0, browser.SizeShare(browser.Entries.Single(e => e.Folder)));
            Assert.Equal(0, browser.SizeShare(browser.Entries.Single(e => e.Name == "empty")));
            Assert.Equal(.75, browser.SizeShare(browser.Entries.Single(e => e.Name == "large")));
            browser.Filter = "small";
            Assert.Equal(.25, browser.SizeShare(Assert.Single(browser.Entries)));
            browser.Filter = "";
            Assert.True(browser.Reorder([browser.Entries[^1]], 0));
            Assert.Equal(.25, browser.SizeShare(browser.Entries[0]));
            File.WriteAllBytes(Path.Combine(temp.FullName, "large"), []);
            await browser.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(1, browser.SizeShare(browser.Entries.Single(e => e.Name == "small")));
            File.WriteAllBytes(Path.Combine(temp.FullName, "small"), []);
            await browser.RefreshCommand.ExecuteAsync(null);
            Assert.All(browser.Entries, e => Assert.Equal(0, browser.SizeShare(e)));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task FailedNavigationPreservesHistoryAndFilter()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var child = temp.CreateSubdirectory("folder");
            File.WriteAllText(Path.Combine(temp.FullName, "Notes.txt"), "");
            var model = new Browser(new VolumeIndex());
            await model.Navigate(temp.FullName);
            Assert.True(model.Entries[0].Folder);
            model.Filter = "NOTE";
            Assert.Equal("Notes.txt", Assert.Single(model.Entries).Name);
            await model.Navigate(child.FullName);
            await model.Navigate(Path.Combine(child.FullName, "missing"));
            Assert.Equal(child.FullName, model.Current);
            await model.BackCommand.ExecuteAsync(null);
            Assert.Equal(temp.FullName, model.Current);
            await model.ForwardCommand.ExecuteAsync(null);
            Assert.Equal(child.FullName, model.Current);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task DirectoryColumnsAndFilterStates()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            dir.CreateSubdirectory("folder");
            File.WriteAllBytes(Path.Combine(dir.FullName, "sample.JPG"), new byte[2048]);
            var model = new Browser(new VolumeIndex());
            await model.Navigate(dir.FullName);
            Assert.Empty(model.Entries[0].Size);
            model.Filter = "jpg";
            var file = Assert.Single(model.Entries);
            Assert.Equal("2 KB", file.Size);
            Assert.Equal("JPG 图像", file.Kind);
            Assert.NotEmpty(file.Date);
            Assert.Equal("匹配 1 / 2 项", model.Status);
            Assert.False(model.Searching);
            model.Filter = "missing";
            Assert.Empty(model.Entries);
            model.Filter = "";
            Assert.Equal(2, model.Entries.Length);
            await model.Navigate(Path.Combine(dir.FullName, "absent"));
            Assert.NotEmpty(model.Error);
            Assert.Equal(dir.FullName, model.Current);
            await model.RefreshCommand.ExecuteAsync(null);
            Assert.Empty(model.Error);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task FilterKeepsFoldersFirstAndNamesAscending()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            dir.CreateSubdirectory("z_sample");
            dir.CreateSubdirectory("m_sample");
            foreach (var name in new[] { "b_sample.txt", "a_sample.txt", "other.txt" })
                File.WriteAllText(Path.Combine(dir.FullName, name), "");
            var model = new Browser(new VolumeIndex());
            await model.Navigate(dir.FullName);
            model.Filter = "SAMPLE";
            Assert.Equal(new[] { "m_sample", "z_sample", "a_sample.txt", "b_sample.txt" },
                model.Entries.Select(e => e.Name));
            Assert.All(model.Entries.Where(e => e.Folder), e => Assert.Empty(e.Size));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ScopedSnapshotIndexesOnlySelectedTestDirectory()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var folder = temp.CreateSubdirectory("scope");
            File.WriteAllText(Path.Combine(folder.FullName, "sample.txt"), "inside");
            File.WriteAllText(Path.Combine(temp.FullName, "sample-outside.txt"), "outside");
            using var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            VolumeIndex.Sync(db, new(1, 10), 0, _ => folder.GetFiles()
                .Select((file, i) => new Node(6 + i, 5, file.Name, false, false)));
            Assert.Equal(Path.Combine(folder.FullName, "sample.txt"),
                Assert.Single(VolumeIndex.Find(db, folder.FullName, "sample")).Path);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task PanesDoNotShareHistorySelectionScopeOrFilters()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var child = dir.CreateSubdirectory("work");
            var left = new Browser(new VolumeIndex());
            var right = new Browser(new VolumeIndex());
            await Task.WhenAll(left.Navigate(dir.FullName), right.Navigate(dir.FullName));
            left.Filter = "work";
            await right.Navigate(child.FullName);
            Assert.True(right.CanBack);
            Assert.False(left.CanBack);
            Assert.Equal(dir.FullName, left.Current);
            Assert.Empty(right.Filter);
            Assert.Empty(right.Entries);
            await right.BackCommand.ExecuteAsync(null);
            Assert.Equal("work", left.Filter);
            Assert.Equal(child.FullName, Assert.Single(left.Entries).Path);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void JournalChangesAndWrap()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        VolumeIndex.Sync(db, new(1, 100), 0, start =>
        {
            Assert.Null(start);
            return [new(6, 5, "old", true, false), new(7, 6, "a_b", false, false), new(8, 5, "abc", false, false)];
        });
        VolumeIndex.Sync(db, new(1, 120), 20, start =>
        {
            Assert.Equal(100L, start);
            return [new(6, 5, "new", true, false), new(8, 5, "abc", false, true)];
        });
        Assert.Equal(@"C:\new\a_b", Assert.Single(VolumeIndex.Find(db, @"C:\", "_")).Path);
        Assert.Empty(VolumeIndex.Find(db, @"C:\", "abc"));
        VolumeIndex.Sync(db, new(1, 200), 150, start =>
        {
            Assert.Null(start);
            return [];
        });
        Assert.Empty(VolumeIndex.Find(db, @"C:\", "new"));
    }

    [Fact]
    public void FailedSyncRollsBackCursorAndFiles()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        VolumeIndex.Sync(db, new(1, 100), 0, _ => [new(6, 5, "keep", false, false)]);
        Assert.Throws<IOException>(() => VolumeIndex.Sync(db, new(2, 200), 0, _ => throw new IOException()));
        Assert.Single(VolumeIndex.Find(db, @"C:\", "keep"));
        VolumeIndex.Sync(db, new(1, 101), 0, start =>
        {
            Assert.Equal(100L, start);
            return [];
        });
    }
}
