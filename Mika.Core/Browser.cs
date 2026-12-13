using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;

namespace Mika.Core;

public record Entry(string Path, bool Folder, string Detail, DateTime? Modified = null, long? Bytes = null)
{
    public string Name => System.IO.Path.GetFileName(Path);
    string Extension => System.IO.Path.GetExtension(Name).ToLowerInvariant();
    public string Kind => Folder ? "文件夹" : Extension switch
    {
        ".jpg" or ".jpeg" => "JPG 图像", ".png" => "PNG 图像", ".pdf" => "PDF 文档",
        ".xlsx" => "Excel 工作表", ".docx" => "Word 文档", ".txt" => "文本文档",
        "" => "文件", _ => Extension[1..].ToUpperInvariant() + " 文件"
    };
    public bool Photo => Extension is ".jpg" or ".jpeg" or ".png" or ".gif" && !Folder;
    public bool Document => !Photo && !Folder;
    public string Glyph => Folder ? "\uE8B7" : Extension switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" => "\uEB9F", ".pdf" => "\uEA90", _ => "\uE8A5"
    };
    public string Date => Modified?.ToString("yyyy/MM/dd   HH:mm") ?? "";
    public string Hint => Detail.Length == 0 || Detail == Path ? Path : Path + "\n" + Detail;
    public string Size => (Folder && Bytes != null ? "≈ " : "") + (Bytes switch
    {
        null => Folder ? Detail : "", < 1024 => $"{Bytes} B", < 1048576 => $"{Bytes / 1024d:0.#} KB",
        < 1073741824 => $"{Bytes / 1048576d:0.#} MB", _ => $"{Bytes / 1073741824d:0.#} GB"
    });
    public string Location => System.IO.Path.GetDirectoryName(Path) ?? "";
    public override string ToString() => Name;
}

public partial class Browser(VolumeIndex index) : ObservableObject
{
    readonly Stack<string> back = new(), forward = new();
    Entry[] contents = [];
    double directoryBytes;

    public double SizeShare(Entry entry) =>
        Searching || directoryBytes <= 0 || entry.Bytes is not > 0
            ? 0 : Math.Min(1, entry.Bytes.Value / directoryBytes);
    string current = "";

    [ObservableProperty] private string address = "";
    [ObservableProperty] private string filter = "";
    [ObservableProperty] private string status = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Idle))] private bool busy;
    public bool Idle => !Busy;
    [ObservableProperty] private Entry[] entries = [];

    [ObservableProperty] private bool searching;
    [ObservableProperty] private string error = "";
    public NavigationState Snapshot() => new(Current, back.ToArray(), forward.ToArray(), LargestFirst);

    public async Task Restore(NavigationState state)
    {
        var oldOrder = LargestFirst;
        LargestFirst = state.LargestFirst;
        if (!await RunAsync(() => LoadAsync(state.Path, null))) { LargestFirst = oldOrder; return; }
        back.Clear();
        forward.Clear();
        foreach (var path in state.Back.Reverse()) back.Push(path);
        foreach (var path in state.Forward.Reverse()) forward.Push(path);
        OnPropertyChanged(nameof(CanBack));
        OnPropertyChanged(nameof(CanForward));
    }

    public bool CanBack => back.Count > 0;
    public bool CanForward => forward.Count > 0;
    public string Current => current;
    public string Heading => Path.GetFileName(current) is { Length: > 0 } name ? name : current;

    public bool TemporaryOrder { get; private set; }

    // The slot is measured before the dragged rows are removed.
    public bool Reorder(IReadOnlyList<Entry> dragged, int slot)
    {
        if (Busy || Searching || slot < 0 || slot > Entries.Length || dragged.Count == 0) return false;
        var selected = dragged.ToHashSet(ReferenceEqualityComparer.Instance);
        var block = Entries.Where(selected.Contains).ToArray();
        if (block.Length != dragged.Count) return false;
        var remaining = Entries.Where(e => !selected.Contains(e)).ToList();
        int offset = Entries.Take(slot).Count(e => !selected.Contains(e));
        remaining.InsertRange(offset, block);
        if (Entries.SequenceEqual(remaining)) return false;

        // Keep hidden rows in their original slots when filtering.
        var updated = (Entry[])contents.Clone();
        int visible = 0;
        for (int i = 0; i < updated.Length && visible < Entries.Length; i++)
            if (ReferenceEquals(contents[i], Entries[visible])) updated[i] = remaining[visible++];
        contents = updated;
        LargestFirst = null;
        TemporaryOrder = true;
        ApplyFilter();
        return true;
    }

    public Entry[] Folders => contents.Where(x => x.Folder).ToArray();
    public void SetUsage(Dictionary<string, Entry> sizes)
    {
        if (Searching) return;
        contents = contents.Select(e => sizes.GetValueOrDefault(e.Path, e)).ToArray();
        directoryBytes = contents.Sum(e => (double)(e.Bytes ?? 0));
        ApplyFilter();
    }

    public bool? LargestFirst { get; private set; }
    public void SortSize()
    {
        LargestFirst = LargestFirst != true;
        if (Searching) Entries = BySize(Entries);
        else ApplyFilter();
    }
    Entry[] BySize(Entry[] rows) => LargestFirst == true ? rows.OrderByDescending(e => e.Bytes).ToArray() :
        rows.OrderBy(e => e.Bytes ?? long.MaxValue).ToArray();

    partial void OnFilterChanged(string value) => ApplyFilter();

    void ApplyFilter()
    {
        Searching = false;
        Error = "";
        Entries = Filter.Length == 0 ? contents :
            contents.Where(e => e.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (LargestFirst.HasValue) Entries = BySize(Entries);
        Status = Filter.Length == 0 ? $"{Entries.Length:N0} 个项目" : $"匹配 {Entries.Length:N0} / {contents.Length:N0} 项";
    }

    async Task<bool> RunAsync(Func<Task> action)
    {
        if (Busy) return false;
        Error = "";
        Busy = true;
        try { await action(); return true; }
        catch (Exception ex)
        {
            Address = current;
            Status = Error = ex.Message;
            return false;
        }
        finally { Busy = false; }
    }

    [RelayCommand] Task GoAsync() => Navigate(Environment.ExpandEnvironmentVariables(Address.Trim().Trim('"')));
    [RelayCommand] Task RefreshAsync() => Navigate(current);
    [RelayCommand] Task UpAsync() => Navigate(Path.GetDirectoryName(current) ?? current);
    [RelayCommand] Task BackAsync() => back.TryPeek(out var path) ? Navigate(path, back) : Task.CompletedTask;
    [RelayCommand] Task ForwardAsync() => forward.TryPeek(out var path) ? Navigate(path, forward) : Task.CompletedTask;

    public Task Navigate(string path) => Navigate(path, null);

    Task Navigate(string path, Stack<string>? source) => RunAsync(() => LoadAsync(path, source));

    public Task<bool> ModifyAsync(Func<Task> operation) => RunAsync(async () =>
    {
        Status = "正在处理文件…";
        try { await operation(); }
        finally { await LoadAsync(current, null); }
    });

    async Task LoadAsync(string path, Stack<string>? source)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("请输入完整的文件夹路径");
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        Status = "正在读取文件夹…";
        var items = await Task.Run(() => new DirectoryInfo(path).EnumerateFileSystemInfos()
            .Select(f => new Entry(f.FullName, f is DirectoryInfo, "", f.LastWriteTime,
                f is FileInfo file ? file.Length : null))
            .OrderByDescending(e => e.Folder).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
        if (current != path && current.Length > 0)
        {
            source?.Pop();
            (source == back ? forward : back).Push(current);
            if (source == null) forward.Clear();
        }
        Address = current = path;

        TemporaryOrder = false;
        contents = items;
        directoryBytes = items.Sum(item => (double)(item.Bytes ?? 0));
        Filter = "";
        ApplyFilter();
        OnPropertyChanged(nameof(Heading));
    }

    public Task Open(Entry item) => item.Folder ? Navigate(item.Path) : RunAsync(() =>
    {
        Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
        return Task.CompletedTask;
    });

    public void ShowResults(Entry[] items)
    {
        Searching = true;
        Entries = items;
        Status = $"搜索结果 {items.Length:N0} 项";
    }

    [RelayCommand]
    Task SearchAsync() => RunAsync(async () =>
    {
        var query = Filter.Trim();
        if (query.Length == 0) throw new IOException("请先输入文件名关键词");
        Status = "正在同步 NTFS 索引…";
        var results = await Task.Run(() => index.Search(current, query));
        Searching = true;
        Entries = results;
        Status = $"{Entries.Length} 个结果（最多 200 个）";
    });
}
