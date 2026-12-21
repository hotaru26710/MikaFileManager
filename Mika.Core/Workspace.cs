namespace Mika.Core;

public record NavigationState(string Path, string[] Back, string[] Forward, bool? LargestFirst)
{
    public int ViewMode { get; init; }
    public bool ShowExtensions { get; init; } = true;
    public bool ShowHidden { get; init; } = true;
    public string? GroupColumn { get; init; }
    public string? SortColumn { get; init; }
    public bool Descending { get; init; }
}
public record LayoutState(NavigationState[] Panes, int Active, string Layout, bool Pinned, string Group, double Width, double Height)
{
    public NavigationState[][]? BackgroundTabs { get; init; }
}
public record Difference(string Relative, string Reason, string? Left, string? Right)
{
    internal bool Folder { get; init; }
    internal CopyReview? Review { get; init; }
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
                (FileInfo f, FileInfo g) => f.LastWriteTimeUtc != g.LastWriteTimeUtc ? "时间不同" : null,
                _ => "类型冲突"
            };
            CopyReview? review = null;
            if (x is FileInfo first && y is FileInfo second && (hash || reason != null))
            {
                var before = TransferJob.ReviewFile(first, token);
                var after = TransferJob.ReviewFile(second, token);
                if (before != null && after != null)
                {
                    if (hash && first.Length == second.Length && !before.SameContent(after)) reason = "内容不同";
                    review = new(before, after);
                }
                else if (hash && first.Length == second.Length)
                    throw new IOException(UiText.T("无法核对文件标识，请改用保留两份的复制方式。"));
            }
            if (reason == null) continue;
            result.Add(new(key, reason, x?.FullName, y?.FullName)
            {
                Folder = x is DirectoryInfo || y is DirectoryInfo, Review = review
            });
        }
        return result.ToArray();
    }

    public static TransferSpec[] Plan(IEnumerable<Difference> selection, string destination,
        bool reverse, Conflict onNewConflict)
    {
        if (onNewConflict is not (Conflict.KeepBoth or Conflict.Skip or Conflict.Ask))
            throw new ArgumentOutOfRangeException(nameof(onNewConflict));
        return selection.Select(item =>
        {
            var source = (reverse ? item.Right : item.Left) ??
                throw new IOException(UiText.T("所选方向缺少源文件，请调整选择"));
            if (item.Folder || item.Reason == "类型冲突")
                throw new IOException(UiText.T("请选择文件行，类型冲突请手动处理"));
            var path = Path.GetFullPath(Path.Combine(destination, item.Relative));
            if (!Versions.Inside(destination, path)) throw new IOException(UiText.T("文件已变化，请重新对比。"));
            var folder = Path.GetDirectoryName(path)!;
            if ((reverse ? item.Left : item.Right) == null)
                return new TransferSpec(source, folder, false, onNewConflict, true, 0);

            var review = item.Review ?? throw new IOException(UiText.T("文件已变化，请重新对比。"));
            if (reverse) review = new(review.Target, review.Source);
            return new TransferSpec(source, folder, false, Conflict.Replace, true, 0)
                { Review = review, SourceId = review.Source.Version.Id };
        }).ToArray();
    }
}
