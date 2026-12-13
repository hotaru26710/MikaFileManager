namespace Mika.Core;

public readonly record struct ColumnWidths(double Date, double Kind, double Size)
{
    public static ColumnWidths Default(double width, bool results) => results
        ? new(width * .55, 0, 0)
        : new(width >= 600 ? Math.Min(206, width * .26) : 0,
            width >= 760 ? Math.Min(164, width * .19) : 0,
            width >= 400 ? 112 : 0);

    public ColumnWidths Fit(double width)
    {
        double excess = Date + Kind + Size + 120 - width;
        if (excess <= 0) return this;
        double date = Math.Max(0, Date - 96), kind = Math.Max(0, Kind - 64), size = Math.Max(0, Size - 72);
        double available = date + kind + size;
        if (available == 0) return this;
        double scale = Math.Min(1, excess / available);
        return new(Date - date * scale, Kind - kind * scale, Size - size * scale);
    }

    public ColumnWidths Resize(double width, int right, double delta)
    {
        Span<double> sizes = [width - Date - Kind - Size, Date, Kind, Size];
        ReadOnlySpan<double> minimum = [120, 96, 64, 72];
        if (right is < 1 or > 3 || sizes[right] == 0) return this;
        int left = right - 1;
        while (left > 0 && sizes[left] == 0) left--;
        if (sizes[left] < minimum[left] || sizes[right] < minimum[right]) return this;
        double change = Math.Clamp(delta, minimum[left] - sizes[left], sizes[right] - minimum[right]);
        sizes[left] += change;
        sizes[right] -= change;
        return new(sizes[1], sizes[2], sizes[3]);
    }
}
