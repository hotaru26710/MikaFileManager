using static Mika.Core.UiText;

namespace Mika.Core;

public static partial class ExplorerFiles
{
    static string Destination(string folder, string name, string extension = "")
    {
        if (!LocalFiles.ValidName(name))
            throw new IOException(T("请输入有效名称，不能包含路径。"));
        if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name += extension;
        if (name.Length > 255) throw new IOException(T("名称不能超过 255 个字符。"));
        return Path.Combine(folder, name);
    }

    public static string CreateText(string folder, string name)
    {
        var path = Destination(folder, name, ".txt");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        return path;
    }
}
