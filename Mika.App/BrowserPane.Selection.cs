using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Mika.Core;
using Windows.Foundation;
using Windows.System;

namespace Mika;

public sealed partial class BrowserPane
{
    void ClearSelection()
    {
        if (listingRows.SelectionCount > 0) Files.DeselectRange(new(0, (uint)listingRows.Count));
    }

    void ApplyRanges(IEnumerable<ItemIndexRange> ranges)
    {
        // Accumulate intervals on the selection source, publishing the final one
        // through ListView so it refreshes its public state and realized rows once.
        ItemIndexRange? pending = null;
        foreach (var range in ranges)
        {
            if (pending != null) listingRows.SelectRange(pending);
            pending = range;
        }
        if (pending != null) Files.SelectRange(pending);
    }

    void InvertSelection()
    {
        var previous = listingRows.GetSelectedRanges();
        ClearSelection();
        ApplyRanges(Complement());

        IEnumerable<ItemIndexRange> Complement()
        {
            int start = 0;
            foreach (var range in previous)
            {
                if (start < range.FirstIndex) yield return new(start, (uint)(range.FirstIndex - start));
                start = range.LastIndex + 1;
            }
            if (start < listingRows.Count) yield return new(start, (uint)(listingRows.Count - start));
        }
    }

    void SelectMatching(Func<Entry, bool> include)
    {
        ClearSelection();
        ApplyRanges(Matches());

        IEnumerable<ItemIndexRange> Matches()
        {
            var rows = Model.Entries;
            int start = 0;
            for (int i = 0; i <= rows.Length; i++)
            {
                if (i < rows.Length && include(rows[i])) continue;
                if (i > start) yield return new(start, (uint)(i - start));
                start = i + 1;
            }
        }
    }

    bool selectionSummaryPending;
    void UpdateSelectionSummary()
    {
        selectionSummaryPending = false;
        int count = listingRows.SelectionCount;
        if (count == 0) { SelectedCount.Text = ""; return; }
        long total = 0;
        int known = 0;
        foreach (var range in listingRows.GetSelectedRanges())
        {
            int end = Math.Min(range.LastIndex, Model.Entries.Length - 1);
            for (int i = range.FirstIndex; i <= end; i++)
            {
                var row = Model.Entries[i];
                if (row.Folder || row.Bytes is not long size || size < 0) continue;
                known++;
                total = total > long.MaxValue - size ? long.MaxValue : total + size;
            }
        }
        var detail = known == 0 ? "" : known == count ? $" · {Mika.Core.VolumeInfo.Format(total)}" :
            F(" · {0} 个文件 {1}", known, Mika.Core.VolumeInfo.Format(total));
        SelectedCount.Text = F("已选中 {0} 项{1}", count, detail);
    }

    string prefix = "";
    long lastCharacter;
    void FindByTyping(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        char ch = e.Character;
        if (InUse || char.IsControl(ch) || char.IsWhiteSpace(ch) || Down(VirtualKey.Control) || Down(VirtualKey.Menu)) return;
        long now = Environment.TickCount64;
        if (now - lastCharacter > 900 || prefix.Length >= 255) prefix = "";
        lastCharacter = now;
        int current = Files.SelectedIndex;
        int match = Model.FindPrefix(prefix + ch, prefix.Length == 0 ? current + 1 : current);
        if (match < 0 && prefix.Length != 0)
        {
            prefix = "";
            match = Model.FindPrefix(ch.ToString(), current + 1);
        }
        if (match < 0) return;
        e.Handled = true;
        prefix += ch;
        Files.SelectedItem = Model.Entries[match];
        Files.ScrollIntoView(Files.SelectedItem);
    }

    readonly DispatcherTimer boxScroll = new() { Interval = TimeSpan.FromMilliseconds(32) };
    Pointer? boxPointer;
    ScrollViewer? boxViewer;
    Point boxOrigin, boxPoint;
    int boxAnchor, boxFirst, boxLast;
    ItemIndexRange[] retained = [];

    void BeginBox(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(ListSurface);
        if (boxPointer != null || InUse || Files.Items.Count == 0 ||
            point.PointerDeviceType != PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed) return;
        // Let ListView own the entire row, including unused space after the name.
        for (var el = args.OriginalSource as DependencyObject; el != null && el != ListSurface; el = VisualTreeHelper.GetParent(el))
            if (el is ListViewItem or ScrollBar or Thumb or ButtonBase || el == InlineRow) return;

        var parent = Files.ItemsPanelRoot as DependencyObject;
        while (parent != null && parent is not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
        if (parent is not ScrollViewer viewer || !ListSurface.CapturePointer(args.Pointer)) return;
        boxPointer = args.Pointer;
        boxViewer = viewer;
        boxPoint = point.Position;
        boxOrigin = new(boxPoint.X, boxPoint.Y + viewer.VerticalOffset);
        boxAnchor = RowAt(boxPoint.Y);
        boxFirst = boxLast = -1;
        retained = Down(VirtualKey.Control) ? Files.SelectedRanges.ToArray() : [];
        if (retained.Length == 0) ClearSelection();
        args.Handled = true;
    }

    // Hit-test realized containers so recycle-bin day headers and scroll offsets are included.
    int RowAt(double y)
    {
        int nearest = Files.Items.Count;
        if (Files.ItemsPanelRoot is not { } panel) return nearest;
        foreach (var child in panel.Children)
        {
            if (child is not ListViewItem row || row.ActualHeight <= 0) continue;
            int index = Files.IndexFromContainer(row);
            if (index < 0) continue;
            double top = row.TransformToVisual(ListSurface).TransformPoint(default).Y;
            if (top <= y && y < top + row.ActualHeight) return index;
            if (top > y) nearest = Math.Min(nearest, index);
        }
        return nearest;
    }

    void MoveBox(object sender, PointerRoutedEventArgs args)
    {
        if (boxPointer?.PointerId != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(ListSurface);
        if (!point.Properties.IsLeftButtonPressed) { StopBox(); return; }
        boxPoint = point.Position;
        UpdateBox(false);
        args.Handled = true;
    }

    void UpdateBox(bool scroll)
    {
        if (boxViewer is not { } viewer) return;
        double height = ListSurface.ActualHeight;
        double x = Math.Clamp(boxPoint.X, 0, ListSurface.ActualWidth);
        double y = Math.Clamp(boxPoint.Y, 0, Math.Max(0, height - 1));
        double origin = boxOrigin.Y - viewer.VerticalOffset;
        if (SelectionBox.Visibility == Visibility.Collapsed &&
            Math.Abs(x - boxOrigin.X) < 4 && Math.Abs(y - origin) < 4) return;
        int direction = y < 22 ? -1 : y > height - 22 ? 1 : 0;
        if (direction == 0) boxScroll.Stop();
        else if (!scroll) boxScroll.Start();
        else viewer.ChangeView(null, Math.Clamp(viewer.VerticalOffset + direction * 16, 0, viewer.ScrollableHeight), null, true);

        double start = Math.Clamp(origin, 0, height);
        SelectionBox.Margin = new Thickness(Math.Min(x, boxOrigin.X), Math.Min(y, start), 0, 0);
        SelectionBox.Width = Math.Abs(x - boxOrigin.X);
        SelectionBox.Height = Math.Abs(y - start);
        SelectionBox.Visibility = Visibility.Visible;

        if (Files.ItemsPanelRoot is ItemsWrapGrid tiles)
        {
            int columns = Math.Max(1, (int)(tiles.ActualWidth / tiles.ItemWidth));
            int left = Math.Max(0, (int)((Math.Min(boxOrigin.X, x) - 8) / tiles.ItemWidth));
            int right = Math.Min(columns - 1, (int)((Math.Max(boxOrigin.X, x) - 8) / tiles.ItemWidth));
            int top = Math.Max(0, (int)(Math.Min(boxOrigin.Y, y + viewer.VerticalOffset) / tiles.ItemHeight));
            int bottom = Math.Min((Files.Items.Count - 1) / columns,
                (int)(Math.Max(boxOrigin.Y, y + viewer.VerticalOffset) / tiles.ItemHeight));
            if (boxFirst == top * columns + left && boxLast == bottom * columns + right) return;
            boxFirst = top * columns + left;
            boxLast = bottom * columns + right;
            ClearSelection();
            ApplyRanges(retained.Concat(TileRanges()));
            return;

            IEnumerable<ItemIndexRange> TileRanges()
            {
                if (left > right) yield break;
                for (int i = top; i <= bottom; i++)
                {
                    int index = i * columns + left;
                    int count = Math.Min(right - left + 1, Files.Items.Count - index);
                    if (count > 0) yield return new(index, (uint)count);
                }
            }
        }
        int end = RowAt(y);
        int first = Math.Min(boxAnchor, end), last = Math.Min(Files.Items.Count - 1, Math.Max(boxAnchor, end));
        if (first == boxFirst && last == boxLast) return;
        if (boxFirst >= 0 && boxFirst <= boxLast)
        {
            if (boxFirst < first) Files.DeselectRange(new(boxFirst, (uint)(first - boxFirst)));
            if (boxLast > last) Files.DeselectRange(new(last + 1, (uint)(boxLast - last)));
            if (boxFirst < first || boxLast > last)
                ApplyRanges(retained);
            if (first < boxFirst) Files.SelectRange(new(first, (uint)(boxFirst - first)));
            if (last > boxLast) Files.SelectRange(new(boxLast + 1, (uint)(last - boxLast)));
        }
        else if (first <= last) Files.SelectRange(new(first, (uint)(last - first + 1)));
        boxFirst = first;
        boxLast = last;
    }

    void EndBox(object sender, PointerRoutedEventArgs args)
    {
        if (boxPointer?.PointerId == args.Pointer.PointerId) StopBox();
    }

    void StopBox()
    {
        if (boxPointer is not { } pointer) return;
        boxScroll.Stop();
        boxPointer = null;
        boxViewer = null;
        retained = [];
        SelectionBox.Visibility = Visibility.Collapsed;
        ListSurface.ReleasePointerCapture(pointer);
    }
}
