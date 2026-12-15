using static Mika.Core.UiText;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;
using System.IO.Enumeration;

namespace Mika.Core;

public record Entry(string Path, bool Folder, string Detail, DateTime? Modified = null, long? Bytes = null)
{
    public string? OriginalPath { get; init; }
    public DateTime? Deleted { get; init; }
    public string DayLabel { get; init; } = "";
    public bool StartsDay => DayLabel.Length > 0;
    public string Name => System.IO.Path.GetFileName(OriginalPath ?? Path);
    string Extension => System.IO.Path.GetExtension(Name).ToLowerInvariant();
    public bool? EmptyFolder { get; init; }
    public bool IsHidden { get; init; }
    public string Kind => Appearance.Kind;
    public string DisplayKind
    {
        get
        {
            var kind = Kind;
            return kind.EndsWith(" 文件", StringComparison.Ordinal) ? F("{0} 文件", kind[..^3]) : T(kind);
        }
    }
    public string Glyph => Appearance.Glyph;
    public uint IconColor => Appearance.Color;
    public string DisplayName(bool extensions)
    {
        var name = Name;
        int dot = name.LastIndexOf('.');
        if (extensions || Folder || dot <= 0) return name;
        // Never mask a program, script, shortcut or unknown file type as a document.
        return PathExtensionCanHide(System.IO.Path.GetExtension(name).ToLowerInvariant()) ? name[..dot] : name;
    }

    static bool PathExtensionCanHide(string ext) => ext is
        ".txt" or ".md" or ".log" or ".pdf" or ".rtf" or ".doc" or ".docx" or ".xls" or ".xlsx" or
        ".ppt" or ".pptx" or ".csv" or ".odt" or ".ods" or ".odp" or ".epub" or ".zip" or ".rar" or ".7z" or
        ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".tiff" or ".avif" or ".heic" or
        ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".mp3" or ".aac" or ".flac" or ".wav" or ".ogg";

    public bool Photo => !Folder && Glyph == "\uEB9F";
    public bool Document => !Folder && !Photo;

    (string Kind, string Glyph, uint Color) Appearance => Folder
        ? ("文件夹", "\uF12B", 0xE4A338u) : Extension switch
    {
        ".doc" or ".docx" or ".docm" or ".dotx" => ("Word 文档", "W", 0x3878D9),
        ".xls" or ".xlsx" or ".xlsm" or ".xlsb" => ("Excel 工作表", "X", 0x239363),
        ".ppt" or ".pptx" or ".pptm" or ".ppsx" => ("PowerPoint 演示", "P", 0xD86737),
        ".pdf" => ("PDF 文档", "\uEA90", 0xDC5053),
        ".txt" or ".log" or ".rtf" or ".odt" => ("文本文档", "\uE8BC", 0x5589A9),
        ".md" or ".markdown" => ("Markdown 文档", "M", 0x487FC1),
        ".csv" or ".tsv" or ".ods" => ("表格数据", "\uE8A9", 0x21936A),
        ".odp" => ("演示文稿", "\uE8BA", 0xD86737),
        ".epub" or ".mobi" or ".azw3" => ("电子书", "\uE8F1", 0xAD7843),
        ".jpg" or ".jpeg" => ("JPG 图像", "\uEB9F", 0x219895),
        ".png" => ("PNG 图像", "\uEB9F", 0x219895),
        ".bmp" or ".webp" or ".gif" or ".tif" or ".tiff" or ".ico" or ".heic" or ".heif" or ".avif"
            or ".dng" or ".raw" or ".jxl" => ("图像", "\uEB9F", 0x219895),
        ".svg" or ".psd" or ".ai" or ".fig" or ".eps" => ("设计文件", "\uE790", 0xAB65CB),
        ".mp3" or ".wav" or ".flac" or ".ogg" or ".opus" or ".aac" or ".m4a" or ".wma"
            or ".aiff" or ".ape" or ".mid" => ("音频", "\uE8D6", 0xCB5795),
        ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".wmv" or ".flv" or ".m4v"
            or ".mpg" or ".mpeg" or ".3gp" => ("视频", "\uE8B2", 0x8962D3),
        ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".zst"
            or ".tgz" or ".jar" or ".cab" => ("压缩包", "\uE7B8", 0xC18232),
        ".exe" or ".msi" or ".msix" or ".appx" or ".apk" => ("应用程序", "\uE74C", 0x4284D1),
        ".lnk" or ".url" => ("快捷方式", "\uE8A7", 0x4284D1),
        ".iso" or ".vhd" or ".vhdx" or ".img" => ("磁盘映像", "\uE7C0", 0x727F98),
        ".ttf" or ".otf" or ".woff" or ".woff2" or ".ttc" => ("字体", "\uE8D2", 0x9865BE),
        ".html" or ".htm" or ".css" or ".scss" or ".vue" => ("网页文件", "\uE774", 0x278BB2),
        ".bat" or ".cmd" or ".ps1" or ".sh" => ("脚本", "\uE756", 0x508BB2),
        ".ini" or ".cfg" or ".conf" or ".toml" or ".yaml" or ".yml" or ".config" => ("配置文件", "\uE713", 0x77849A),
        ".obj" or ".stl" or ".gltf" or ".glb" or ".fbx" => ("3D 模型", "\uE74C", 0x9080CD),
        ".db" or ".sqlite" or ".sqlite3" => ("数据库", "\uE7C0", 0x278BB2),
        ".json" or ".xml" or ".jsonc" => ("数据文件", "\uE943", 0xB38336),
        var ext when PreviewReader.Code.Contains(ext) => ("源代码", "\uE943", 0x398F93),
        var ext => (ext.Length == 0 ? "文件" : ext[1..].ToUpperInvariant() + " 文件", "\uE7C3", 0x7C889E)
    };
    public string Date => Modified?.ToString("yyyy/MM/dd   HH:mm") ?? "";
    public string Hint => OriginalPath ?? (Detail.Length == 0 || Detail == Path ? Path : Path + "\n" + Detail);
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
    (string? Column, bool Descending) contentsOrder;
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
    string error = "";
    public string Error
    {
        get => error;
        set
        {
            if (!SetProperty(ref error, value) && value.Length > 0) OnPropertyChanged();
        }
    }
    public NavigationState Snapshot() => new(Current, back.ToArray(), forward.ToArray(), LargestFirst)
    {
        ShowHidden = ShowHidden, SortColumn = SortColumn, Descending = Descending
    };

    public async Task Restore(NavigationState state)
    {
        var oldOrder = LargestFirst;
        var previous = (SortColumn, Descending, ShowHidden);
        ShowHidden = state.ShowHidden;
        LargestFirst = state.LargestFirst;
        SortColumn = state.Path == Bin ? "Deleted" : LargestFirst.HasValue ? "Size" : "Name";
        Descending = state.Path == Bin || LargestFirst == true;
        if (state.SortColumn is "Name" or "Date" or "Kind" or "Size")
            (SortColumn, Descending) = (state.SortColumn, state.Descending);
        if (!await RunAsync(() => LoadAsync(state.Path, null))) { (SortColumn, Descending, ShowHidden) = previous; LargestFirst = oldOrder; return; }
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
    public const string Computer = "此电脑";
    public bool InComputer => Current == Computer;
    public static bool IsLocation(string path) => path == Computer || Path.IsPathFullyQualified(path);
    public const string Bin = "回收站";
    public bool InBin => Current == Bin;
    public string Heading => InComputer || InBin ? T(current) : Path.GetFileName(current) is { Length: > 0 } name ? name : current;

    public bool TemporaryOrder { get; private set; }

    public int FindPrefix(string prefix, int start)
    {
        if (prefix.Length == 0 || Entries.Length == 0) return -1;
        if (start < 0 || start >= Entries.Length) start = 0;
        for (int i = 0; i < Entries.Length; i++)
        {
            int index = (start + i) % Entries.Length;
            var row = Entries[index];
            if (Path.GetFileName((row.OriginalPath ?? row.Path).AsSpan()).StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase))
                return index;
        }
        return -1;
    }

    // The slot is measured before the dragged rows are removed.
    public bool Reorder(IReadOnlyList<Entry> dragged, int slot)
    {
        if (Busy || InBin || Searching || slot < 0 || slot > Entries.Length || dragged.Count == 0) return false;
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
            if (ReferenceEquals(updated[i], Entries[visible])) updated[i] = remaining[visible++];
        contents = updated;
        contentsOrder = default;
        LargestFirst = null;
        SortColumn = null;
        TemporaryOrder = true;
        ApplyFilter();
        return true;
    }

    public Entry[] Folders => contents.Where(x => x.Folder).ToArray();
    public void SetUsage(Dictionary<string, Entry> sizes)
    {
        if (Searching || InBin) return;
        contents = contents.Select(e => sizes.GetValueOrDefault(e.Path, e)).ToArray();
        if (contentsOrder.Column == "Size") contentsOrder = default;
        directoryBytes = contents.Sum(e => (double)(e.Bytes ?? 0));
        ApplyFilter();
    }

    public bool? LargestFirst { get; private set; }
    public string? SortColumn { get; private set; } = "Name";
    public bool Descending { get; private set; }
    public void SortSize() => Sort("Size");
    bool NextDirection(string column) =>
        column == SortColumn ? !Descending : column is "Date" or "Size" or "Deleted";

    public void Sort(string column)
    {
        var descending = NextDirection(column);
        CommitSort(column, descending, Ordered(Searching ? Entries : contents, column, descending));
    }

    public Task SortAsync(string column) => RunAsync(async () =>
    {
        bool descending = NextDirection(column);
        bool results = Searching;
        while (results == Searching)
        {
            var source = results ? Entries : contents;
            var ordered = await Task.Run(() => Ordered(source, column, descending));
            if (results != Searching || results && !ReferenceEquals(source, Entries)) return;
            // Folder size updates may have replaced the directory snapshot while we sorted.
            if (!results && !ReferenceEquals(source, contents)) continue;
            CommitSort(column, descending, ordered);
            return;
        }
    });

    void CommitSort(string column, bool descending, Entry[] ordered)
    {
        SortColumn = column;
        Descending = descending;
        TemporaryOrder = false;
        LargestFirst = column == "Size" ? descending : null;
        if (Searching) Entries = ordered;
        else
        {
            contents = ordered;
            contentsOrder = (column, descending);
            ApplyFilter();
        }
    }

    static Entry[] Ordered(IEnumerable<Entry> rows, string column, bool descending)
    {
        if (column == "Deleted")
            return (descending ? rows.OrderByDescending(e => e.Deleted) : rows.OrderBy(e => e.Deleted)).ToArray();
        var groups = rows.OrderByDescending(e => e.Folder);
        IOrderedEnumerable<Entry> Order<T>(Func<Entry,T> key, IComparer<T>? comparer = null) =>
            descending ? groups.ThenByDescending(key, comparer) : groups.ThenBy(key, comparer);
        var ordered = column switch
        {
            "Date" => Order(e => e.Modified),
            "Location" => Order(e => e.Location, StringComparer.CurrentCultureIgnoreCase),
            "Size" => Order(e => e.Bytes ?? (descending ? -1 : long.MaxValue)),
            "Kind" => Order(e => e.Kind, StringComparer.CurrentCultureIgnoreCase),
            _ => Order(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        return column == "Name" ? ordered.ToArray() :
            ordered.ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    partial void OnFilterChanged(string value) => ApplyFilter();

    public string ResultLocations { get; private set; } = "";
    public string ResultScope { get; private set; } = "";
    public bool? FoldersOnly { get; private set; }
    public long? MinimumBytes { get; private set; }
    public DateTime? ModifiedSince { get; private set; }
    public bool HasConditions => FoldersOnly.HasValue || MinimumBytes.HasValue || ModifiedSince.HasValue;

    public void SetConditions(bool? folders, long? bytes, DateTime? since)
    {
        FoldersOnly = folders;
        MinimumBytes = bytes;
        ModifiedSince = since;
        ApplyFilter();
    }

    void ApplyFilter()
    {
        Searching = false;
        Error = "";
        // Keep the full directory in display order so typing only scans the rows once.
        if (SortColumn != null && contentsOrder != (SortColumn, Descending))
        {
            contents = Ordered(contents, SortColumn, Descending);
            contentsOrder = (SortColumn, Descending);
        }
        var visible = Filter.Length == 0 && !HasConditions ? contents :
            contents.Where(e => (FoldersOnly == null || e.Folder == FoldersOnly)
                && (MinimumBytes == null || e.Bytes >= MinimumBytes)
                && (ModifiedSince == null || e.Modified >= ModifiedSince)
                && (Filter.Length == 0 || Path.GetFileName((e.OriginalPath ?? e.Path).AsSpan())
                    .Contains(Filter, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (InBin && SortColumn == "Deleted")
        {
            DateTime? previous = null;
            var cutoff = DateTime.Today.AddMonths(-1);
            visible = visible.Select(e =>
            {
                var day = e.Deleted?.Date;
                var label = day >= cutoff && day != previous ? day.Value.ToString("yyyy/MM/dd") : "";
                previous = day;
                return e with { DayLabel = label };
            }).ToArray();
        }
        Entries = visible;
        Status = Filter.Length == 0 && !HasConditions ? F("{0:N0} 个项目", Entries.Length) : F("匹配 {0:N0} / {1:N0} 项", Entries.Length, contents.Length);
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

    public bool ShowHidden { get; set; } = true;
    public event Action<Entry>? FileLocated;

    [RelayCommand] Task GoAsync() => RunAsync(async () =>
    {
        var path = Environment.ExpandEnvironmentVariables(Address.Trim().Trim('"'));
        if (path == "~") path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.Length == 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') path += @"\";
        if (path.Length > 0 && path != Computer && path != Bin && Path.IsPathFullyQualified(current))
            path = Path.GetFullPath(path, current);
        if (Path.IsPathFullyQualified(path) && await Task.Run(() => File.Exists(path)))
        {
            path = Path.GetFullPath(path);
            await LoadAsync(Path.GetDirectoryName(path)!, null);
            var item = Entries.FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (item == null) throw new IOException(T("文件已移动或被隐藏。"));
            FileLocated?.Invoke(item);
        }
        else await LoadAsync(path, null);
    });
    [RelayCommand] Task RefreshAsync() => Navigate(current);
    [RelayCommand] Task UpAsync() => InBin || InComputer ? Task.CompletedTask : Navigate(Path.GetDirectoryName(current) ?? Computer);
    [RelayCommand] Task BackAsync() => back.TryPeek(out var path) ? Navigate(path, back) : Task.CompletedTask;
    [RelayCommand] Task ForwardAsync() => forward.TryPeek(out var path) ? Navigate(path, forward) : Task.CompletedTask;

    public Task Navigate(string path) => Navigate(path, null);

    public Task JumpHistory(bool previous, int index, string expected)
    {
        var source = previous ? back : forward;
        if (index < 0 || index >= source.Count || source.ElementAt(index) != expected) return Task.CompletedTask;
        return RunAsync(() => LoadAsync(expected, source, index));
    }

    Task Navigate(string path, Stack<string>? source) => RunAsync(() => LoadAsync(path, source));

    public Task<bool> ModifyAsync(Func<Task> operation) => RunAsync(async () =>
    {
        Status = T("正在处理文件…");
        try { await operation(); }
        finally { await LoadAsync(current, null); }
    });

    // NTFS often enumerates each group in display order. Verify it during the
    // single read, falling back to the same stable culture-aware sort if needed.
    static Entry[] ReadByName(IEnumerable<Entry> rows)
    {
        List<Entry> folders = [], files = [];
        bool ordered = true;
        foreach (var entry in rows)
        {
            var group = entry.Folder ? folders : files;
            if (ordered && group.Count > 0 &&
                Path.GetFileName(group[^1].Path.AsSpan()).CompareTo(Path.GetFileName(entry.Path.AsSpan()),
                    StringComparison.CurrentCultureIgnoreCase) > 0)
                ordered = false;
            group.Add(entry);
        }
        if (!ordered) return Ordered(folders.Concat(files), "Name", false);
        return [.. folders, .. files];
    }

    async Task LoadAsync(string path, Stack<string>? source, int skip = 0)
    {
        bool computer = path == Computer;
        bool bin = path == Bin && OperatingSystem.IsWindows();
        if (!bin && !IsLocation(path)) throw new IOException(T("请输入完整的文件夹路径"));
        if (!bin && !computer) path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        Status = T("正在读取文件夹…");
        bool resetOrder = bin != InBin || SortColumn == null || bin && source != null;
        string column = resetOrder ? (bin ? "Deleted" : "Name") : SortColumn!;
        bool descending = resetOrder ? bin : Descending;
        var recycled = bin && OperatingSystem.IsWindows() ? await ShellFiles.ReadBinAsync() : null;
        double bytes = 0;
        var items = computer ? Array.Empty<Entry>() : await Task.Run(() =>
        {
            if (recycled != null)
            {
                bytes = recycled.Sum(item => (double)(item.Bytes ?? 0));
                return Ordered(recycled, column, descending);
            }
            // Read metadata directly from the directory record without allocating FileInfo per row.
            var rows = new FileSystemEnumerable<Entry>(path,
                (ref FileSystemEntry f) =>
                {
                    long? length = f.IsDirectory ? null : f.Length;
                    bytes += length ?? 0;
                    return new Entry(f.ToFullPath(), f.IsDirectory, "", f.LastWriteTimeUtc.LocalDateTime, length)
                    {
                        IsHidden = (f.Attributes & FileAttributes.Hidden) != 0
                    };
                },
                new EnumerationOptions { AttributesToSkip = ShowHidden ? 0 : FileAttributes.Hidden, IgnoreInaccessible = false, BufferSize = 65536 });
            return column == "Name" && !descending ? ReadByName(rows) : Ordered(rows, column, descending);
        });
        if ((current != path || source != null) && current.Length > 0)
        {
            var destination = source == back ? forward : back;
            destination.Push(current);
            if (source == null) forward.Clear();
            else
            {
                // Only mutate the stacks after the destination was successfully read.
                for (int i = 0; i < skip; i++) destination.Push(source.Pop());
                source.Pop();
            }
        }
        if (resetOrder) LargestFirst = null;
        SortColumn = column;
        Descending = descending;
        Address = current = path;

        TemporaryOrder = false;
        contents = items;
        contentsOrder = (column, descending);
        directoryBytes = bytes;
        FoldersOnly = null;
        MinimumBytes = null;
        ModifiedSince = null;
        if (Filter.Length == 0) ApplyFilter();
        else Filter = ""; // OnFilterChanged applies the new contents.
        OnPropertyChanged(nameof(Heading));
    }

    public Task Open(Entry item) => item.OriginalPath != null ? RestoreItems([item]) : item.Folder ? Navigate(item.Path) : RunAsync(async () =>
    {
        if (OperatingSystem.IsWindows() && item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var folder = await Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows()) return null;
                try
                {
                    var target = ShellLink.Target(item.Path);
                    return Directory.Exists(target) ? target : null;
                }
                catch (System.Runtime.InteropServices.COMException) { return null; }
            });
            if (folder != null) { await LoadAsync(folder, null); return; }
        }
        Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
    });

    public Task<bool> RestoreItems(Entry[] rows, string? destination = null) =>
        ModifyAsync(() => OperatingSystem.IsWindows()
            ? ShellFiles.RestoreAsync(rows, destination) : throw new PlatformNotSupportedException());

    public void ShowResults(Entry[] items, string locations = "")
    {
        ResultLocations = locations;
        ResultScope = locations.Length == 0 ? T("查找结果") : T("索引范围");
        Searching = true;
        Entries = items;
        Status = F("搜索结果 {0:N0} 项", items.Length);
    }

    [RelayCommand]
    Task SearchAsync() => RunAsync(async () =>
    {
        var query = Filter.Trim();
        if (query.Length == 0) throw new IOException(T("请先输入文件名关键词"));
        Status = T("正在同步 NTFS 索引…");
        var results = await Task.Run(() => index.Search(current, query));
        ResultLocations = Path.GetPathRoot(current) ?? current;
        ResultScope = F("全盘 {0}", Path.GetPathRoot(current));
        Searching = true;
        Entries = results;
        Status = F("{0} 个结果（最多 200 个）", Entries.Length);
    });
}
