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

    void GripEnter(object sender, PointerRoutedEventArgs e) => ProtectedCursor = resizeCursor;
    void GripExit(object sender, PointerRoutedEventArgs e) => ProtectedCursor = arrowCursor;

    (bool Results, int Visible) ColumnMode()
    {
        var defaults = ColumnWidths.Default(Header.ActualWidth, Model.Searching);
        return (Model.Searching, defaults.Kind > 0 ? 4 : defaults.Date > 0 ? 3 : defaults.Size > 0 ? 2 : 1);
    }

    void ResizeColumn(object sender, DragDeltaEventArgs args)
    {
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
        var next = ColumnWidths.Default(width, Model.Searching);
        if (customWidths.TryGetValue(ColumnMode(), out var saved))
        {
            next = saved.Fit(width);
        }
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
        columns[1].Width = new GridLength(widths.Date);
        columns[2].Width = new GridLength(widths.Kind);
        columns[3].Width = new GridLength(widths.Size);
    }
}
