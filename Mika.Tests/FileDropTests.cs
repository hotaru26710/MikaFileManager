using Mika.Core;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace Mika.Tests;

[SupportedOSPlatform("windows")]
public sealed class FileDropTests
{
    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemArray
    {
        void BindToHandler();
        void GetPropertyStore();
        void GetPropertyDescriptionList();
        void GetAttributes();
        void GetCount(out uint count);
        void GetItemAt(uint index, out IShellItem item);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName(uint type, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHCreateShellItemArrayFromDataObject(IDataObject data, in Guid iid, out IShellItemArray items);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ShellCanResolveARealSelectionFromTheDataObject(bool sameFolder, bool longPath)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var parent = longPath ? root.CreateSubdirectory(new string('长', 144)).CreateSubdirectory(new string('文', 144)) : root;
            var folder = parent.CreateSubdirectory("文件夹");
            string[] paths = [folder.FullName, Path.Combine(parent.FullName, "内容 1.txt"), Path.Combine(sameFolder ? parent.FullName : folder.FullName, "😀.txt")];
            File.WriteAllText(paths[1], "first");
            File.WriteAllText(paths[2], "second");
            using var package = await FileDropPackage.CreateAsync(paths, false);
            ClipboardProbe.Verify(package.Data, paths, false);
            AssertSelection(package.Data, paths);
            if (sameFolder) AssertMenuSelection(paths);
        }
        finally { root.Delete(true); }
    }

    internal static void AssertMenuSelection(string[] paths)
    {
        var selection = SystemMenu.SelectionObject<IDataObject>(0, paths);
        try { AssertSelection(selection, paths); }
        finally { Marshal.ReleaseComObject(selection); }
    }

    static void AssertSelection(IDataObject data, string[] paths)
    {
        SHCreateShellItemArrayFromDataObject(data, typeof(IShellItemArray).GUID, out var items);
        try
        {
            items.GetCount(out var count);
            Assert.Equal((uint)paths.Length, count);
            for (uint i = 0; i < count; i++)
            {
                items.GetItemAt(i, out var item);
                try
                {
                    item.GetDisplayName(0x80058000, out var path);
                    Assert.Equal(paths[i], path);
                }
                finally { Marshal.ReleaseComObject(item); }
            }
        }
        finally { Marshal.ReleaseComObject(items); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShellReadsOrderedPathsAndEffectWithoutTouchingClipboard(bool move)
    {
        string[] paths = [@"C:\文件 夹\目录", @"D:\日本語\😀.txt", @"\\share\文档\a b.zip",
            @"F:\" + new string('长', 169) + @"\" + new string('长', 168)];
        using var package = new FileDropPackage(paths, move);
        ClipboardProbe.Verify(package.Data, paths, move);
        Assert.False(package.IsCurrent);
    }

    [Fact]
    public async Task ChangingTheCallerArrayCannotRedirectTheDropAfterPreparationStarts()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var original = root.CreateSubdirectory("original").FullName;
            var replacement = root.CreateSubdirectory("replacement").FullName;
            var paths = new[] { original };
            var pending = FileDropPackage.CreateAsync(paths, true);
            paths[0] = replacement;
            using var package = await pending;
            ClipboardProbe.Verify(package.Data, [original], true);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task CanceledPreparationDoesNotReturnPartialData()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileDropPackage.CreateAsync([Path.GetTempPath()], true, stop.Token));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("C:\\a\0C:\\b")]
    public async Task InvalidPathsNeverCreateAPartialObject(string path)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => FileDropPackage.CreateAsync([path], true));
        Assert.Throws<ArgumentException>(() => new FileDropPackage([], false));
        Assert.Throws<ArgumentException>(() => new FileDropPackage([@"C:\ok", path], false));
    }
}
