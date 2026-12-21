using System.Globalization;
using static Mika.Core.UiText;

namespace Mika.Core;

public partial class Browser
{
    // Keep the normal sort available when zooming out of Details. Only the first
    // entry of a group gets a header and only in the display array.
    Entry[]? grouped;
    bool details = true;
    public string? GroupColumn { get; private set; }
    public bool Grouped => details && !Searching && grouped != null;

    static string? ValidGroup(string? column) => column is "Date" or "Size" or "Kind" ? column : null;

    public Task GroupAsync(string? column)
    {
        if (!details || InBin || InComputer || Searching || column == GroupColumn || column != ValidGroup(column))
            return Task.CompletedTask;
        return RunAsync(async () =>
        {
            while (!Searching)
            {
                var source = contents;
                var result = column == null ? null : await Task.Run(() => BuildGroups(source, column, DateTime.Today));
                if (Searching) return;
                if (!ReferenceEquals(contents, source)) continue;
                var position = CapturePosition?.Invoke(false);
                GroupColumn = column;
                grouped = result;
                ApplyFilter();
                if (position != null) RestorePosition?.Invoke(position);
                return;
            }
        });
    }

    public void SetDetailsView(bool enabled)
    {
        if (details == enabled) return;
        details = enabled;
        if (grouped != null && !Searching) ApplyFilter();
    }

    Entry[]? GroupDirectory(Entry[] rows) =>
        GroupColumn == null || InComputer || InBin ? null : BuildGroups(rows, GroupColumn, DateTime.Today);

    internal static Entry[] BuildGroups(Entry[] sorted, string column, DateTime today)
    {
        if (column == "Kind")
        {
            var kinds = new Entry.KindNames();
            var result = new Entry[sorted.Length];
            int index = 0;
            foreach (var group in sorted.GroupBy(kinds.For).OrderByDescending(g => g.First().Folder)
                .ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                int start = index;
                foreach (var row in group) result[index++] = row;
                result[start] = result[start] with { GroupLabel = group.Key };
            }
            return result;
        }
        if (column == "Size")
        {
            string[] labels = [T("文件夹"), "≥ 1 GiB", "128 MiB – < 1 GiB", "1 MiB – < 128 MiB", "< 1 MiB", "0 B", T("未知")];
            static int Size(Entry row) => row.Folder ? 0 : row.Bytes switch
            {
                >= 1L << 30 => 1,
                >= 128L << 20 => 2,
                >= 1L << 20 => 3,
                > 0 => 4,
                0 => 5,
                _ => 6
            };
            return ByBand(sorted, labels, Size);
        }

        var yesterday = today.AddDays(-1);
        int offset = (7 + (int)today.DayOfWeek - (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek) % 7;
        var week = today.AddDays(-offset);
        var lastWeek = week.AddDays(-7);
        var month = today.AddDays(1 - today.Day);
        string[] periods = [T("未来"), T("今天"), T("昨天"), T("本周"), T("上周"), T("本月"), T("更早"), T("未知")];
        int Period(Entry row)
        {
            if (row.Modified?.Date is not DateTime day) return 7;
            if (day > today) return 0;
            if (day == today) return 1;
            if (day == yesterday) return 2;
            if (day >= week) return 3;
            if (day >= lastWeek) return 4;
            if (day >= month) return 5;
            return 6;
        }
        return ByBand(sorted, periods, Period);
    }

    // Stable counting sort for the fixed set of date and size ranges. Each row
    // needs a byte of scratch space instead of another growing list of references.
    static Entry[] ByBand(Entry[] rows, string[] labels, Func<Entry, int> band)
    {
        var ranks = new byte[rows.Length];
        var positions = new int[labels.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            ranks[i] = (byte)band(rows[i]);
            positions[ranks[i]]++;
        }
        int start = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            int count = positions[i];
            positions[i] = start;
            start += count;
        }
        var result = new Entry[rows.Length];
        for (int i = 0; i < rows.Length; i++)
            result[positions[ranks[i]]++] = rows[i];
        start = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            if (positions[i] == start) continue;
            result[start] = result[start] with { GroupLabel = labels[i] };
            start = positions[i];
        }
        return result;
    }

    bool Matches(Entry row) =>
        (FoldersOnly == null || row.Folder == FoldersOnly)
        && (MinimumBytes == null || row.Bytes >= MinimumBytes)
        && (ModifiedSince == null || row.Modified >= ModifiedSince)
        && (Filter.Length == 0 || Path.GetFileName((row.OriginalPath ?? row.Path).AsSpan())
            .Contains(Filter, StringComparison.OrdinalIgnoreCase));

    Entry[] FilterRows(Entry[] rows)
    {
        if (Filter.Length == 0 && !HasConditions) return rows;
        if (!Grouped) return rows.Where(Matches).ToArray();
        List<Entry> visible = [];
        string? pending = null;
        foreach (var row in rows)
        {
            if (row.HasGroupLabel) pending = row.GroupLabel;
            if (!Matches(row)) continue;
            visible.Add(pending == null || row.HasGroupLabel ? row : row with { GroupLabel = pending });
            pending = null;
        }
        return visible.ToArray();
    }
}
