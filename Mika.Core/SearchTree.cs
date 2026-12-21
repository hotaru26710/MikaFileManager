using static Mika.Core.UiText;
namespace Mika.Core;

public sealed record SearchRow(int Level, string Context, string Glyph, string Label, string FullPath, Entry? Item)
{
    public bool HasContext => Context.Length > 0;
    public bool IsGroup => Item == null;
    public bool IsResult => Item != null;
    public double Indent => 12 + Math.Min(Level, 6) * 20;
    public string Metadata => Item == null ? "" : Item.Folder ? T("文件夹") : Item.Size;

    public static string FileType(Entry item) => item.Folder ? T("文件夹") :
        Path.GetExtension(item.Name).ToLowerInvariant() is { Length: > 0 } ext ? ext : T("无扩展名");

    public static IEnumerable<SearchRow> Build(string? directory, IEnumerable<Entry> results)
    {
        foreach (var group in results.GroupBy(e => directory ?? Path.GetPathRoot(e.Path)!, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key))
        {
            var root = Path.TrimEndingDirectorySeparator(group.Key);
            yield return new(0, F("{0} 项", group.Count()), directory == null ? "\uEDA2" : "\uE8B7", root, root, null);
            var folders = group.Where(e => e.Folder).Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            (string Parent, string Hint) Branch(Entry item)
            {
                var parent = item.Location;
                int depth = 0;
                while (!string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) && !folders.Contains(parent))
                {
                    depth++;
                    parent = Path.GetDirectoryName(parent) ?? root;
                }
                var hint = depth == 0 ? "" : (depth > 1 ? F("省略 {0} 层  ›", depth - 1) + "  " : "") + Path.GetFileName(item.Location);
                return (parent, hint);
            }
            var children = group.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                .Select(e => (Item: e, Edge: Branch(e))).ToLookup(x => x.Edge.Parent, StringComparer.OrdinalIgnoreCase);
            IEnumerable<SearchRow> Rows(string parent, int level)
            {
                foreach (var (item, edge) in children[parent])
                {
                    yield return new(level, edge.Hint,
                        item.Glyph, item.Name, item.Path, item);
                    if (item.Folder)
                        foreach (var row in Rows(item.Path, level + 1)) yield return row;
                }
            }
            foreach (var row in Rows(root, 0)) yield return row;
        }
    }
}
