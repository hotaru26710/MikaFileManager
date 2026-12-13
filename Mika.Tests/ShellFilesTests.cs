using Mika.Core;

namespace Mika.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class ShellFilesTests
{
    [Fact]
    public async Task CopyMoveRenameAndRefresh()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var destination = root.CreateSubdirectory("target").FullName;
            var a = Path.Combine(root.FullName, "a.txt");
            var b = Path.Combine(root.FullName, "b.txt");
            File.WriteAllText(a, "a");
            File.WriteAllText(b, "b");
            var model = new Browser(new VolumeIndex());
            await model.Navigate(destination);
            await model.ModifyAsync(() => ShellFiles.ExecuteAsync(FileAction.Copy, [a,b], destination, 0));
            Assert.Equal(2, model.Entries.Length);
            Assert.False(await model.ModifyAsync(() => throw new IOException("模拟传输失败")));
            Assert.Equal("模拟传输失败", model.Status);
            Assert.True(model.Idle);
            Assert.Equal(2, model.Entries.Length);
            Assert.True(File.Exists(a));
            await ShellFiles.ExecuteAsync(FileAction.Rename, [a], "renamed.txt", 0);
            var renamed = Path.Combine(root.FullName, "renamed.txt");
            Assert.False(File.Exists(a));
            await ShellFiles.ExecuteAsync(FileAction.Move, [renamed], destination, 0);
            Assert.False(File.Exists(renamed));
            Assert.Equal("a", File.ReadAllText(Path.Combine(destination, "renamed.txt")));
            await ShellFiles.ExecuteAsync(FileAction.Copy, [b], root.FullName, 0);
            Assert.Equal(2, root.GetFiles().Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task MoveToSameFolderDoesNotReportSuccessfulTransfer()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "sample.txt");
            File.WriteAllText(file, "original");
            var model = new Browser(new VolumeIndex());
            await model.Navigate(root.FullName);
            var completed = await model.ModifyAsync(() =>
                ShellFiles.ExecuteAsync(FileAction.Move, [file], root.FullName, 0));
            Assert.False(completed);
            Assert.Contains("未移动", model.Status);
            Assert.Equal("original", File.ReadAllText(file));
            Assert.Single(model.Entries);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RejectInvalidTargets()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Rename, [path], @"..\escape"));
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Copy, [path], path));
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Move, [Path.GetDirectoryName(path)!], path));
        Assert.Throws<IOException>(() => ShellFiles.Validate(FileAction.Delete, [Path.GetPathRoot(path)!], ""));
    }
}
