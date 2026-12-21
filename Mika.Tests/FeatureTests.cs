using Mika.Core;

namespace Mika.Tests;

public partial class FeatureTests : IDisposable
{
    readonly string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,
        "Fixtures", Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void EmptyFoldersAreDistinctFromZeroByteFilesAndSkippedPaths()
    {
        Assert.True(FolderUsage.IsEmpty(root));
        var empty = Path.Combine(root, "empty");
        Assert.False(FolderUsage.IsEmpty(empty));
        File.WriteAllBytes(empty, []);
        File.SetAttributes(empty, FileAttributes.Hidden);
        Assert.False(FolderUsage.IsEmpty(root));
        for (int i = 0; i < 96; i++) File.WriteAllBytes(Path.Combine(root, i.ToString()), [1, 2]);
        Assert.Equal(new FolderUsage(192, 97, 0, 0), FolderUsage.Read(root, false, default));
        long allocation = Directory.EnumerateFiles(root).Sum(path => FolderUsage.Inspect(path).Allocation);
        Assert.Equal(new FolderUsage(allocation, 97, 0, 0), FolderUsage.Read(root, true, default));
        Assert.Throws<OperationCanceledException>(() => FolderUsage.Read(root, false, new(true)));
    }

    [Fact]
    public void FileIconsUseOriginalNamesAndDistinctOfficeColors()
    {
        var word = new Entry("recycled", false, "") { OriginalPath = "Report.DOCX" };
        var excel = new Entry("Data.xlsx", false, "");
        Assert.Equal("Word 文档", word.Kind);
        Assert.NotEqual(word.Glyph, excel.Glyph);
        Assert.NotEqual(word.IconColor, excel.IconColor);
        Assert.True(new Entry("a.WEBP", false, "").Photo);
        Assert.False(new Entry("a.png", true, "").Photo);
        Assert.Equal("XYZ 文件", new Entry("a.xyz", false, "").Kind);
    }

    [Fact]
    public void SourceLanguageIconsAreDistinctAndStable()
    {
        var python = new Entry("main.py", false, "");
        var cplusplus = new Entry("engine.cpp", false, "");
        var cheader = new Entry("engine.hpp", false, "");
        var csharp = new Entry("Program.cs", false, "");
        var javascript = new Entry("app.mjs", false, "");
        var typescript = new Entry("ui.tsx", false, "");
        var json = new Entry("data.json", false, "");
        var html = new Entry("index.html", false, "");
        Assert.Equal(("Python", "Py"), (python.Kind, python.Glyph));
        Assert.Equal(("C++", "C++"), (cplusplus.Kind, cplusplus.Glyph));
        Assert.Equal(cplusplus.Glyph, cheader.Glyph);
        Assert.Equal(("C#", "C#"), (csharp.Kind, csharp.Glyph));
        Assert.Equal(("JavaScript", "JS"), (javascript.Kind, javascript.Glyph));
        Assert.Equal(("TypeScript", "TS"), (typescript.Kind, typescript.Glyph));
        Assert.Equal(("JSON", "{}"), (json.Kind, json.Glyph));
        Assert.Equal(("HTML", "H"), (html.Kind, html.Glyph));
        Assert.Equal(5, new[] { python.IconColor, cplusplus.IconColor, csharp.IconColor, javascript.IconColor, typescript.IconColor }
            .Distinct().Count());
        Assert.NotEqual(python.Glyph, cplusplus.Glyph);
        Assert.NotEqual(json.IconColor, html.IconColor);
        Assert.Equal("CMake", new Entry("CMakeLists.txt", false, "").Kind);
        Assert.Equal("Makefile", new Entry("Makefile", false, "").Kind);
        Assert.False(python.Photo);
    }

    [Fact]
    public void PreviewReadsSubtitlesAndOpenDocumentText()
    {
        var path = Path.Combine(root, "sample.srt");
        File.WriteAllText(path, "字幕");
        Assert.Equal("字幕", PreviewReader.Read(path, default));
        var doc = Path.Combine(root, "sample.odt");
        using (var archive = System.IO.Compression.ZipFile.Open(doc, System.IO.Compression.ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("content.xml").Open()))
            writer.Write("<document><p>文档正文</p></document>");
        Assert.Contains("文档正文", PreviewReader.Read(doc, default));
        var other = Path.Combine(root, "sample.xyz");
        File.WriteAllText(other, "unknown");
        Assert.Throws<NotSupportedException>(() => PreviewReader.Read(other, default));
    }

    [Fact]
    public void WalkHonorsScopeAndCancellation()
    {
        Assert.Empty(TreeScan.Walk(root, default, ex => throw ex));
        Directory.CreateDirectory(Path.Combine(root, "跳过"));
        File.WriteAllText(Path.Combine(root, "文件.txt"), "abc");
        Assert.Single(TreeScan.Walk(root, default, ex => throw ex, p => p.EndsWith("跳过")));
        Assert.Throws<OperationCanceledException>(() =>
            TreeScan.Walk(root, new(true), ex => throw ex).ToArray());
    }
}
public partial class FeatureTests
{
    [Fact]
    public void CatalogReconcilesChanges()
    {
        var file = Path.Combine(root, "abc");
        using var catalog = new Catalog(Path.Combine(root, "db"), root, []);
        File.WriteAllText(file, "one");
        catalog.Update(default);
        Assert.Equal(3, Assert.Single(catalog.Find((_, _) => true, default, "ABC")).Bytes);
        File.Delete(file);
        catalog.Invalidate(file);
        catalog.Update(default);
        Assert.Empty(catalog.Find((_, _) => true, default));
    }
}
public partial class FeatureTests
{
    [Theory]
    [InlineData("py:wenjian ext:zip size:>=1KB")]
    [InlineData("py:wj modified:today type:file")]
    [InlineData("name:*.zip fuzzy:文z regex:件\\.z")]
    public void Queries(string text)
    {
        var query = new NameQuery(text);
        Assert.True(query.Matches(new("文件.zip", false, "", DateTime.Today, 1024), DateTime.Today));
        Assert.False(query.Matches(new("other", true, ""), DateTime.Today));
    }
}
public partial class FeatureTests
{
    [Fact]
    public void UsageCountsNestedFiles()
    {
        var child = Directory.CreateDirectory(Path.Combine(root, "数据"));
        File.WriteAllBytes(Path.Combine(child.FullName, "zero"), []);
        File.WriteAllBytes(Path.Combine(root, "bytes"), [1, 2, 3]);
        Assert.Equal(new FolderUsage(3, 2, 1, 0), FolderUsage.Read(root, false, default));
    }
}
public partial class FeatureTests
{
    [Fact]
    public async Task RestoreHistoryAndCompareContent()
    {
        var a = Directory.CreateDirectory(Path.Combine(root, "a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(root, "b")).FullName;
        File.WriteAllText(Path.Combine(a, "same"), "123");
        File.WriteAllText(Path.Combine(b, "same"), "321");
        Assert.Equal("内容不同", Assert.Single(DirectoryComparison.Compare(a, b, true, default)).Reason);
        var first = new Browser(new());
        await first.Navigate(a);
        await first.Navigate(b);
        var second = new Browser(new());
        await second.Restore(first.Snapshot());
        await second.BackCommand.ExecuteAsync(null);
        Assert.Equal(a, second.Current);
    }
}
public partial class FeatureTests
{
    [Fact]
    public async Task CopyCanPauseCancelAndKeepBoth()
    {
        var source = Path.Combine(root, "sample.txt");
        File.WriteAllText(source, "123");
        var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        var dest = Path.Combine(output, "sample.txt");
        File.WriteAllText(dest, "old");
        var job = new TransferJob(new(source, output, false, Conflict.KeepBoth, true, 0));
        job.Running.Reset();
        var copy = Task.Run(job.Copy);
        await Task.Delay(50);
        Assert.False(copy.IsCompleted);
        job.Running.Set();
        await copy;
        Assert.Empty(job.Errors);
        Assert.Equal("old", File.ReadAllText(dest));
        Assert.Equal("123", File.ReadAllText(Path.Combine(output, "sample (2).txt")));
        var cancelled = new TransferJob(job.Spec with { Conflict = Conflict.Replace });
        cancelled.Cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(cancelled.Copy);
        Assert.Equal("123", File.ReadAllText(source));
        Assert.Equal("old", File.ReadAllText(dest));
    }

    [Fact]
    public void KeepBothDirectoryUsesWholeFolderName()
    {
        var input = Directory.CreateDirectory(Path.Combine(root, "in")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(input, "Photos.2024")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "new");
        var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        var existing = Directory.CreateDirectory(Path.Combine(output, "Photos.2024")).FullName;
        File.WriteAllText(Path.Combine(existing, "a.txt"), "old");
        var job = new TransferJob(new(source, output, false, Conflict.KeepBoth, true, 0));
        job.Copy();
        Assert.Empty(job.Errors);
        Assert.Equal("old", File.ReadAllText(Path.Combine(existing, "a.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(output, "Photos.2024 (2)", "a.txt")));
    }
}
public partial class FeatureTests
{
    [Fact]
    public void PreviewLimitsAndCorruptArchives()
    {
        var path = Path.Combine(root, "损坏.zip");
        File.WriteAllText(path, "invalid");
        Assert.Throws<InvalidDataException>(() => PreviewReader.Read(path, default));
        var txt = Path.Combine(root, "huge.txt");
        using (var stream = File.Create(txt)) stream.SetLength(1024 * 1024);
        Assert.Contains("128 KiB", PreviewReader.Read(txt, default));
        var json = Path.Combine(root, "a.json");
        File.WriteAllText(json, "{\"key\":1}");
        Assert.Contains("\n", PreviewReader.Read(json, default));
        Assert.Throws<OperationCanceledException>(() => PreviewReader.Read(json, new(true)));
    }
}
public partial class FeatureTests
{
    [Fact]
    public void CatalogSizeFilterUsesNestedTotals()
    {
        var child = Directory.CreateDirectory(Path.Combine(root, "a", "b")).FullName;
        File.WriteAllBytes(Path.Combine(child, "test"), [1, 2, 3]);
        using var catalog = new Catalog(Path.Combine(root, "db"), root, []);
        catalog.Update(default);
        var query = new NameQuery("type:folder size:>2B");
        var totals = catalog.Totals(default);
        Assert.Equal(2, catalog.Find(query.Matches, default, totals: totals).Count());
        Assert.Equal(3, totals[root].Bytes);
    }
}
public partial class FeatureTests
{
    [Fact]
    public void MeshDoesNotRequestRemoteBuffers()
    {
        var model = Path.Combine(root, "test.obj");
        File.WriteAllText(model, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3");
        Assert.Single(MeshReader.Read(model, default));
        var remote = Path.Combine(root, "external.gltf");
        File.WriteAllText(remote, """{"buffers":[{"uri":"https://invalid.invalid/test"}]}""");
        Assert.Throws<InvalidDataException>(() => MeshReader.Read(remote, default));
    }
}
public partial class FeatureTests
{
    [Fact]
    public void FailedFileCanRetryWithoutRecopyingSiblings()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "in")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        var busy = Path.Combine(source, "busy");
        File.WriteAllText(busy, "123");
        File.WriteAllText(Path.Combine(source, "ok"), "456");
        var job = new TransferJob(new(source, output, false, Conflict.KeepBoth, true, 0));
        using (File.Open(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) job.Copy();
        Assert.Equal(1, job.Done);
        var retry = new TransferJob(Assert.Single(job.FailedFiles));
        retry.Copy();
        Assert.Empty(retry.Errors);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(output, "in")).Length);
    }

    [Fact]
    public void TrigramsTrackDeletesAndRebuilds()
    {
        var path = Path.Combine(root, "中文查询.txt");
        var db = Path.Combine(root, "db");
        File.WriteAllText(path, "abc");
        using (var index = new Catalog(db, root, []))
        {
            index.Update(default);
            Assert.Single(index.Find((_, _) => true, default, "中文查"));
            File.Delete(path);
            index.Invalidate(path);
            index.Update(default);
            Assert.Empty(index.Find((_, _) => true, default, "中文查"));
        }
        using var next = new Catalog(db, root, []);
        next.Update(default);
        Assert.Empty(next.Find((_, _) => true, default));
    }
}
public partial class FeatureTests
{
    [Fact]
    public void ResumeChecksExistingPrefixAndSource()
    {
        var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        var path = Path.Combine(root, "file.bin");
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        var point = ResumePoint.Capture(path);
        var spec = new TransferSpec(path, output, false, Conflict.KeepBoth, true, 0, point);
        File.WriteAllBytes(point.Partial(output), [1, 9]);
        var corrupt = new TransferJob(spec);
        corrupt.Copy();
        Assert.Contains("已有数据", Assert.Single(corrupt.Errors));
        File.WriteAllBytes(point.Partial(output), [1, 2]);
        var ok = new TransferJob(spec);
        ok.Copy();
        Assert.Empty(ok.Errors);
        Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(output, "file.bin")));
        File.WriteAllBytes(path, [9]);
        var changed = new TransferJob(spec);
        changed.Copy();
        Assert.Contains("源文件已变化", Assert.Single(changed.Errors));
    }
}
public partial class FeatureTests
{
    [Fact]
    public void ListLocal7ZipWithoutExtraction()
    {
        string archive = Path.Combine(root, "sample.7z");
        if (!File.Exists(ArchiveListing.Executable))
        {
            File.WriteAllBytes(archive, []);
            Assert.Throws<NotSupportedException>(() => PreviewReader.Read(archive, default));
            return;
        }
        File.WriteAllText(Path.Combine(root, "inside.txt"), "test");
        var start = new System.Diagnostics.ProcessStartInfo(ArchiveListing.Executable)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "a", "sample.7z", "inside.txt" }
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        File.Delete(Path.Combine(root, "inside.txt"));
        Assert.Contains("inside.txt", PreviewReader.Read(archive, default));
        Assert.Single(Directory.GetFiles(root));
    }
}
