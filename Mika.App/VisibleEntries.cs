using System.Collections;
using System.Collections.Specialized;
using Mika.Core;

namespace Mika;

// Keep a stable ItemsSource so WinUI recycles row templates on navigation.
// IList exposes the browser snapshot without copying or notifying once per file.
sealed class VisibleEntries : IList, INotifyCollectionChanged
{
    Entry[] items = [];
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public void Reset(Entry[] entries)
    {
        items = entries;
        CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Reset));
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
