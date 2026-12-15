using System.Security.Cryptography;

namespace Mika.Core;

public record NavigationState(string Path, string[] Back, string[] Forward, bool? LargestFirst)
{
    public int ViewMode { get; init; }
    public bool ShowExtensions { get; init; } = true;
    public bool ShowHidden { get; init; } = true;
    public string? SortColumn { get; init; }
    public bool Descending { get; init; }
}
public record LayoutState(NavigationState[] Panes, int Active, string Layout, bool Pinned, string Group, double Width, double Height)
{
    public NavigationState[][]? BackgroundTabs { get; init; }
}
public record Difference(string Relative, string Reason, string? Left, string? Right)
{
    public override string ToString() => $"{UiText.T(Reason)}  ·  {Relative}";
}

public static class DirectoryComparison
{
    public static Difference[] Compare(string left, string right, bool hash, CancellationToken token)
    {
        Dictionary<string, FileSystemInfo> Read(string path) => TreeScan.Walk(path, token, ex => throw ex)
            .ToDictionary(f => Path.GetRelativePath(path, f.FullName), StringComparer.OrdinalIgnoreCase);
        var a = Read(left);
        var b = Read(right);
        var result = new List<Difference>();
        byte[] Digest(string path)
        {
            using var stream = File.OpenRead(path);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            int n;
            while ((n = stream.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                digest.AppendData(buffer, 0, n);
            }
            return digest.GetHashAndReset();
        }
        foreach (var key in a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var x = a.GetValueOrDefault(key);
            var y = b.GetValueOrDefault(key);
            string? reason = (x, y) switch
            {
                (null, _) => "仅右侧", (_, null) => "仅左侧",
                (DirectoryInfo, DirectoryInfo) => null,
                (FileInfo f, FileInfo g) when f.Length != g.Length => "大小不同",
                (FileInfo f, FileInfo g) when hash && !Digest(f.FullName).SequenceEqual(Digest(g.FullName)) => "内容不同",
                (FileInfo f, FileInfo g) => f.LastWriteTimeUtc != g.LastWriteTimeUtc ? "时间不同" : null,
                _ => "类型冲突"
            };
            if (reason != null) result.Add(new(key, reason, x?.FullName, y?.FullName));
        }
        return result.ToArray();
    }
}
