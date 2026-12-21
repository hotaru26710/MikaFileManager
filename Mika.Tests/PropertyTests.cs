using System.Runtime.InteropServices;
using Mika.Core;

namespace Mika.Tests;

public sealed class PropertyTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("mika-details-");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLinkW(string link, string source, nint security);

    public void Dispose() => root.Delete(true);

    [Fact]
    public void FileAndFolderMetadataUseTheSelectedObject()
    {
        var file = Path.Combine(root.FullName, "测试.txt");
        File.WriteAllText(file, "12345");
        File.SetAttributes(file, FileAttributes.Hidden);
        var details = FolderUsage.Details(file);
        Assert.Equal(5, details.Bytes);
        Assert.Equal(FolderUsage.Inspect(file).Allocation, details.Allocation);
        Assert.Equal(1u, details.Links);
        Assert.False(details.Folder || details.Restricted);
        Assert.True(details.Attributes.HasFlag(FileAttributes.Hidden));
        Assert.Equal(File.GetCreationTimeUtc(file), details.Created.ToUniversalTime());
        Assert.Equal(File.GetLastWriteTimeUtc(file), details.Modified.ToUniversalTime());
        Assert.Equal(TransferJob.Identity(file), details.Identity);
        Assert.True(FolderUsage.Details(root.FullName).Folder);
    }

    [Fact]
    public void OverlappingSelectionsCountPathsOnceAndShareDiskAllocationAcrossFolders()
    {
        var first = root.CreateSubdirectory("a");
        var second = root.CreateSubdirectory("a-b");
        var child = first.CreateSubdirectory("nested");
        var file = Path.Combine(child.FullName, "a.txt");
        var link = Path.Combine(second.FullName, "b.txt");
        File.WriteAllBytes(file, new byte[8000]);
        Assert.True(CreateHardLinkW(link, file, 0));
        var meta = FolderUsage.Details(file);
        Assert.Equal(2u, meta.Links);
        Assert.True(meta.Allocation > 0);
        File.WriteAllBytes(Path.Combine(first.FullName, "empty"), []);
        foreach (var paths in new[]
        {
            new[] { second.FullName, first.FullName },
            new[] { file, child.FullName, first.FullName + Path.DirectorySeparatorChar, link, link, first.FullName }
        })
        {
            var totals = FolderUsage.Measure(paths, default);
            Assert.Equal(new SelectionUsage(16000, meta.Allocation, 3, 1, 0), totals);
        }
        var ordinary = FolderUsage.Read(root.FullName, false, default);
        Assert.Equal(new FolderUsage(8000, 3, 3, 0), ordinary);
        Assert.Equal(meta.Allocation, FolderUsage.Read(root.FullName, true, default).Bytes);
    }

    [Fact]
    public void UnavailableInputsAreReportedAndCancellationIsNotPartialSuccess()
    {
        var absent = Path.Combine(root.FullName, "gone.txt");
        var path = Path.Combine(root.FullName, "locked.txt");
        var ok = Path.Combine(root.FullName, "ok.txt");
        File.WriteAllText(ok, "abc");
        using var locked = File.Create(path);
        var totals = FolderUsage.Measure([absent, path, ok], default);
        Assert.Equal(2, totals.Skipped);
        Assert.Equal(1, totals.Files);
        Assert.Equal(3, totals.Bytes);
        Assert.Throws<ArgumentException>(() => FolderUsage.Measure(["relative"], default));
        Assert.Throws<OperationCanceledException>(() => FolderUsage.Measure([path], new(true)));
        Assert.ThrowsAny<System.ComponentModel.Win32Exception>(() => FolderUsage.Details(absent));
    }
}
