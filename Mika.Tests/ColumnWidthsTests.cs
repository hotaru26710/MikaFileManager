using Mika.Core;

namespace Mika.Tests;

public class ColumnWidthsTests
{
    [Fact]
    public void EachDividerOnlyChangesItsNeighbours()
    {
        var widths = ColumnWidths.Default(1000, false);
        Assert.Equal(new(186, 164, 112), widths.Resize(1000, 1, 20));
        Assert.Equal(new(226, 144, 112), widths.Resize(1000, 2, 20));
        Assert.Equal(new(206, 144, 132), widths.Resize(1000, 3, -20));
        Assert.Equal(72, widths.Resize(1000, 3, 2000).Size);
        Assert.Equal(120, 1000 - widths.Resize(1000, 1, -2000).Date - widths.Kind - widths.Size);
    }

    [Fact]
    public void ShrinkingWindowPreservesMinimums()
    {
        var fit = new ColumnWidths(900, 64, 72).Fit(760);
        Assert.Equal(new(504, 64, 72), fit);
    }

    [Fact]
    public void HiddenColumnsAreSkipped()
    {
        Assert.Equal(new(0, 0, 92), ColumnWidths.Default(500, false).Resize(500, 3, 20));
        Assert.Equal(new(176, 0, 92), ColumnWidths.Default(600, false).Resize(600, 3, 20));
        Assert.Equal(default, ColumnWidths.Default(320, false).Resize(320, 3, 20));
        Assert.Equal(new(540, 0, 0), ColumnWidths.Default(1000, true).Resize(1000, 1, 10));
    }
}
