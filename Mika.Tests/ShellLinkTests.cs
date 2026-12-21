using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Mika.Core;

namespace Mika.Tests;

[SupportedOSPlatform("windows")]
public sealed class ShellLinkTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MikaLinks-");
    public void Dispose() => root.Delete(true);

    Entry Source(string name)
    {
        string path = Path.Combine(root.FullName, name);
        File.WriteAllText(path, "original");
        return new(path, false, "");
    }

    [Theory]
    [InlineData("含 空格 🌱.txt")]
    [InlineData("a.b.c.txt")]
    [InlineData("100% result.txt")]
    public void WindowsReadsTargetAndWorkingDirectoryWithoutResolving(string name)
    {
        var entry = Source(name);
        string shortcut = ShellLink.Create(entry, "sample");
        Assert.Equal(entry.Path, ShellLink.Target(shortcut));
        // Use the Windows Shell's Unicode reader, independently of Mika's IPersistFile.
        // WScript.Shell reads TargetPath using the current ANSI code page.
        dynamic app = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        object? folder = null, item = null, link = null;
        try
        {
            folder = app.NameSpace(root.FullName);
            item = ((dynamic)folder).ParseName(Path.GetFileName(shortcut));
            link = ((dynamic)item).GetLink;
            Assert.Equal(entry.Path, (string)((dynamic)link).Path);
            Assert.Equal(entry.Location, (string)((dynamic)link).WorkingDirectory);
            Assert.Equal("", (string)((dynamic)link).Arguments);
        }
        finally
        {
            if (link != null) Marshal.FinalReleaseComObject(link);
            if (item != null) Marshal.FinalReleaseComObject(item);
            if (folder != null) Marshal.FinalReleaseComObject(folder);
            Marshal.FinalReleaseComObject(app);
        }
    }

    [Theory]
    [InlineData("a.b.c.txt")]
    [InlineData("100% result.txt")]
    public void LegacyWindowsScriptHostCanReadAndCreateShortcuts(string name)
    {
        var entry = Source(name);
        var shortcut = ShellLink.Create(entry, "sample");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            dynamic existing = shell.CreateShortcut(shortcut);
            try
            {
                Assert.Equal(entry.Path, (string)existing.TargetPath);
                Assert.Equal(entry.Location, (string)existing.WorkingDirectory);
                Assert.Equal("", (string)existing.Arguments);
            }
            finally { Marshal.FinalReleaseComObject(existing); }
            string legacy = Path.Combine(root.FullName, "legacy.lnk");
            dynamic writer = shell.CreateShortcut(legacy);
            try
            {
                writer.TargetPath = entry.Path;
                writer.Save();
            }
            finally { Marshal.FinalReleaseComObject(writer); }
            Assert.Equal(entry.Path, ShellLink.Target(legacy));
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    [Fact]
    public async Task ConcurrentLinkDropsPreserveEveryLinkAndUnrelatedFile()
    {
        var entry = Source("photo.jpg");
        string folder = root.CreateSubdirectory("target").FullName;
        var taken = Path.Combine(folder, "photo.jpg.lnk");
        File.WriteAllText(taken, "keep");
        var paths = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            ShellLink.CreateIn(entry, folder))));
        Assert.Equal(16, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("keep", File.ReadAllText(taken));
        Assert.All(paths, path => Assert.Equal(entry.Path, ShellLink.Target(path)));
        Assert.Equal(17, Directory.GetFiles(folder).Length);
        Assert.Empty(Directory.GetFiles(folder, "*.part"));
    }

    [Fact]
    public void ExplicitNameCannotOverwriteOrEscape()
    {
        var entry = Source("note");
        string taken = Path.Combine(root.FullName, "taken.lnk");
        File.WriteAllText(taken, "existing");
        foreach (var name in new[] { "taken", "taken.lnk", "CON.txt", "..\\escape", "test:stream" })
            Assert.Throws<IOException>(() => ShellLink.Create(entry, name));
        Assert.Equal("existing", File.ReadAllText(taken));
        Assert.Equal(2, root.GetFileSystemInfos().Length);
    }

    [Fact]
    public void MissingSourceAndCancellationCannotLeavePartialFiles()
    {
        var file = Source("gone.txt");
        Assert.Throws<OperationCanceledException>(() => ShellLink.CreateIn(file, root.FullName, new(true)));
        File.Delete(file.Path);
        Assert.Throws<FileNotFoundException>(() => ShellLink.CreateIn(file, root.FullName));
        Assert.Empty(root.GetFileSystemInfos());
    }

    [Fact]
    public void LongSuggestedNameDoesNotSplitAUnicodeTextElement()
    {
        var entry = new Entry(Path.Combine(root.FullName, string.Concat(Enumerable.Repeat("a\u0308", 125)) + ".txt"), false, "");
        string suggested = ShellLink.Suggestion(entry);
        Assert.True(LocalFiles.ValidName(suggested));
        Assert.EndsWith(".lnk", suggested);
        Assert.EndsWith("\u0308", suggested[..suggested.IndexOf(" - ", StringComparison.Ordinal)]);
    }
}
