namespace Mika.Core;

public record FileReference(string Path, string? Identity, string[] Tags)
{
    public static FileReference Capture(string path, params string[] tags) =>
        new(path, Directory.Exists(path) ? FolderUsage.DirectoryIdentity(path) : FolderUsage.Inspect(path).Id, tags);

    public bool Valid()
    {
        try { return Identity != null && Capture(Path).Identity == Identity; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

public record CollectionSpace(string Name, string Root, string Query, FileReference[] References,
    LayoutState[] Tabs, string Color = "Blue", string Icon = "★", string Group = "", int Order = 0)
{
    public Entry[] Resolve(PlatformStore store, string[] tags, CancellationToken token)
    {
        var refs = References.Where(r => tags.All(t => r.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)));
        if (string.IsNullOrWhiteSpace(Query))
            return refs.Where(r => r.Valid()).Select(r => new Entry(r.Path, r.Identity!.StartsWith("dir:",StringComparison.Ordinal), string.Join(", ", r.Tags))).ToArray();

        var ids = refs.Select(r => r.Identity).OfType<string>().ToHashSet();
        var query = new NameQuery(Query);
        Directory.CreateDirectory(store.Root);
        using var catalog = new Catalog(Path.Combine(store.Root,"collections.db"), Root, [store.Root]);
        catalog.Update(token);
        return catalog.Find(query.Matches, token, query.Literal)
            .Where(e => tags.Length == 0 || (!e.Folder && ids.Contains(FolderUsage.Inspect(e.Path).Id)))
            .Take(5000).ToArray();
    }
}
