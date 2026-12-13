namespace Mika.Core;

public enum DropZone { Before, After, Folder }

public static class DropTarget
{
    public static bool ShouldCopy(bool folderTarget, bool control, bool shift)
        => control || (!folderTarget && !shift);

    public static DropZone Hit(bool folder, double y, double height)
    {
        double edge = Math.Min(8, height / 4);
        if (folder && y >= edge && y < height - edge) return DropZone.Folder;
        return y < height / 2 ? DropZone.Before : DropZone.After;
    }
}
