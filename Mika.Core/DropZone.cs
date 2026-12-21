namespace Mika.Core;

public enum DropZone { Before, After, Folder }
public enum DropEffect { Copy, Move, Link }

public static class DropTarget
{
    public static string? CommonRoot(IEnumerable<Entry> rows)
    {
        string? root = null;
        foreach (var row in rows)
        {
            if (!Path.IsPathFullyQualified(row.Path)) return null;
            var candidate = Path.GetPathRoot(row.Path.AsSpan());
            if (root == null) root = candidate.ToString();
            else if (!candidate.Equals(root, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return root;
    }

    public static DropEffect Effect(string? sourceRoot, string target, bool control, bool shift, bool alt)
    {
        if (alt || control && shift) return DropEffect.Link;
        if (control) return DropEffect.Copy;
        if (shift) return DropEffect.Move;
        // Unknown or mixed external sources must not be moved implicitly.
        return sourceRoot != null && Path.GetPathRoot(target.AsSpan()).Equals(sourceRoot, StringComparison.OrdinalIgnoreCase)
            ? DropEffect.Move : DropEffect.Copy;
    }

    public static bool CanTransferTo(Entry[] sources, string directory, bool move)
    {
        if (sources.Length == 0 || !Path.IsPathFullyQualified(directory)) return false;
        var target = Path.TrimEndingDirectorySeparator(directory);
        foreach (var source in sources)
        {
            if (move && target.Equals(source.Location, StringComparison.OrdinalIgnoreCase)) return false;
            if (source.Folder && Versions.Inside(source.Path, target)) return false;
        }
        return true;
    }

    public static DropZone Hit(bool folder, double y, double height)
    {
        double edge = Math.Min(8, height / 4);
        if (folder && y >= edge && y < height - edge) return DropZone.Folder;
        return y < height / 2 ? DropZone.Before : DropZone.After;
    }
}
