using System.Collections;
using System.Collections.Specialized;
using Microsoft.UI.Xaml.Data;
using Mika.Core;

namespace Mika;

// Keep a stable ItemsSource so WinUI recycles row templates on navigation.
// IList exposes the browser snapshot without copying or notifying once per file.
sealed partial class VisibleEntries : IList, INotifyCollectionChanged, ISelectionInfo
{
    Entry[] items = [];
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public void Reset(Entry[] entries)
    {
        selection.Clear();
        SelectionCount = 0;
        snapshot = null;
        items = entries;
        CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Reset));
    }

    // Implement ISelectionInfo to prevent WinUI from materializing and then
    // removing every SelectedItems entry individually. Intervals are disjoint,
    // inclusive and sorted. WinUI can enumerate an earlier snapshot while editing.
    readonly List<ItemIndexRange> selection = [];
    ItemIndexRange[]? snapshot;
    public int SelectionCount { get; private set; }
    public Entry? FirstSelected => selection.Count == 0 ? null : items[selection[0].FirstIndex];
    public IReadOnlyList<ItemIndexRange> GetSelectedRanges() => snapshot ??= selection.ToArray();

    int LowerBound(int index)
    {
        int low = 0, high = selection.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (selection[mid].LastIndex < index) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    public bool IsSelected(int index)
    {
        int i = LowerBound(index);
        return i < selection.Count && selection[i].FirstIndex <= index;
    }

    public void SelectRange(ItemIndexRange range)
    {
        int first = Math.Max(0, range.FirstIndex), last = Math.Min(items.Length - 1, range.LastIndex);
        if (first > last || range.Length == 0) return;
        int start = LowerBound(first - 1), end = start;
        while (end < selection.Count && selection[end].FirstIndex <= last + 1)
        {
            var old = selection[end++];
            first = Math.Min(first, old.FirstIndex);
            last = Math.Max(last, old.LastIndex);
            SelectionCount -= (int)old.Length;
        }
        selection.RemoveRange(start, end - start);
        selection.Insert(start, new(first, (uint)(last - first + 1)));
        SelectionCount += last - first + 1;
        snapshot = null;
    }

    public void DeselectRange(ItemIndexRange range)
    {
        int first = Math.Max(0, range.FirstIndex), last = Math.Min(items.Length - 1, range.LastIndex);
        if (first > last || range.Length == 0) return;
        int start = LowerBound(first), end = start;
        while (end < selection.Count && selection[end].FirstIndex <= last)
            SelectionCount -= (int)selection[end++].Length;
        if (start == end) return;
        int left = selection[start].FirstIndex, right = selection[end - 1].LastIndex;
        selection.RemoveRange(start, end - start);
        if (left < first)
        {
            selection.Insert(start++, new(left, (uint)(first - left)));
            SelectionCount += first - left;
        }
        if (last < right)
        {
            selection.Insert(start, new(last + 1, (uint)(right - last)));
            SelectionCount += right - last;
        }
        snapshot = null;
    }

    public Entry[] SelectedRows()
    {
        var result = new Entry[SelectionCount];
        int offset = 0;
        foreach (var range in selection)
        {
            Array.Copy(items, range.FirstIndex, result, offset, range.Length);
            offset += (int)range.Length;
        }
        return result;
    }

    public int Count => items.Length;
    public object? this[int index] { get => items[index]; set => throw new NotSupportedException(); }
    public int IndexOf(object? value) => value is Entry e ? Array.IndexOf(items, e) : -1;
    public bool Contains(object? value) => IndexOf(value) >= 0;
    public IEnumerator GetEnumerator() => items.GetEnumerator();
    public void CopyTo(Array array, int index) => items.CopyTo(array, index);
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}
