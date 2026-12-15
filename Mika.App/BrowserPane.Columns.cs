using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Mika.Core;

namespace Mika;

public sealed partial class BrowserPane
{
    readonly Dictionary<(bool Results, int Visible), ColumnWidths> customWidths = new();
    readonly InputCursor resizeCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    readonly InputCursor arrowCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    ColumnWidths widths;
    (bool Results, int Visible, bool Custom)? appliedMode;

    void GripEnter(object sender, PointerRoutedEventArgs e) => ProtectedCursor = resizeCursor;
    void GripExit(object sender, PointerRoutedEventArgs e) => ProtectedCursor = arrowCursor;

    (bool Results, int Visible) ColumnMode()
    {
        var defaults = ColumnWidths.Default(Header.ActualWidth, Model.Searching);
        return (Model.Searching, defaults.Kind > 0 ? 4 : defaults.Date > 0 ? 3 : defaults.Size > 0 ? 2 : 1);
    }

    void ResizeColumn(object sender, DragDeltaEventArgs args)
    {
        if (appliedMode is { Custom: false })
        {
            var columns = Header.ColumnDefinitions;
            widths = new(columns[1].ActualWidth, columns[2].ActualWidth, columns[3].ActualWidth);
        }
        var next = widths.Resize(Header.ActualWidth, Grid.GetColumn((Thumb)sender), args.HorizontalChange);
        if (next == widths) return;
        customWidths[ColumnMode()] = next;
        LayoutColumns();
    }

    void ResetColumns(object sender, DoubleTappedRoutedEventArgs args)
    {
        customWidths.Remove(ColumnMode());
        LayoutColumns();
    }

    void LayoutColumns()
    {
        double width = Header.ActualWidth;
        var mode = ColumnMode();
        bool custom = customWidths.TryGetValue(mode, out var saved);
        var next = custom ? saved.Fit(width) : ColumnWidths.Default(width, mode.Results);
        var key = (mode.Results, mode.Visible, custom);
        // Star columns follow every pixel of the drag without rewriting every row.
        if (appliedMode == key && (!custom || next == widths)) return;
        appliedMode = key;
        widths = next;
        ApplyWidths(Header);
        foreach (var grip in Header.Children.OfType<Thumb>())
            grip.Visibility = Show(Header.ColumnDefinitions[Grid.GetColumn(grip)].Width.Value > 0);
        if (Files?.ItemsPanelRoot == null) return;
        foreach (var item in Files.ItemsPanelRoot.Children)
            if (item is ListViewItem { ContentTemplateRoot: Grid row }) ApplyWidths(row);
    }

    void ApplyWidths(Grid grid)
    {
        var columns = grid.ColumnDefinitions;
        if (columns.Count == 0) return;
        bool automatic = appliedMode is { Custom: false };
        bool location = automatic && Model.Searching;
        bool date = automatic && !location && widths.Date > 0;
        bool kind = automatic && widths.Kind > 0;
        columns[0].Width = new GridLength(location ? 45 : kind ? 47 : date ? 69 : 100, GridUnitType.Star);
        columns[1].MaxWidth = date ? 206 : double.PositiveInfinity;
        columns[2].MaxWidth = kind ? 164 : double.PositiveInfinity;
        columns[1].Width = location || date ? new GridLength(location ? 55 : 31, GridUnitType.Star) : new GridLength(widths.Date);
        columns[2].Width = kind ? new GridLength(22, GridUnitType.Star) : new GridLength(widths.Kind);
        columns[3].Width = new GridLength(widths.Size);
        if (grid == Header) return;
        // Zero-width cells otherwise still participate in text measurement and trimming.
        grid.Children[2].Visibility = Show(!Model.Searching && widths.Date > 0);
        grid.Children[3].Visibility = Show(widths.Kind > 0);
        grid.Children[4].Visibility = grid.Children[6].Visibility = Show(widths.Size > 0);
        grid.Children[5].Visibility = Show(Model.Searching);
    }
}
