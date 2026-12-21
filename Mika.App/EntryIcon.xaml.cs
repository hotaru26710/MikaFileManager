using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Mika.Core;

namespace Mika;

public sealed partial class EntryIcon : UserControl
{
    static readonly SemaphoreSlim probes = new(2);
    static readonly FontFamily icons = new("Segoe MDL2 Assets");
    static readonly FontFamily letters = new("Segoe UI");
    int generation;

    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(Entry), typeof(EntryIcon), new PropertyMetadata(null,
            (sender, _) => ((EntryIcon)sender).Update()));

    public Entry? Item
    {
        get => (Entry?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public EntryIcon()
    {
        InitializeComponent();
        Loaded += (_, _) => Update();
        Unloaded += (_, _) => generation++;
    }

    async void Update()
    {
        int current = ++generation;
        if (!IsLoaded || Item is not { } item) return;
        FolderShape.Visibility = item.Folder ? Visibility.Visible : Visibility.Collapsed;
        Tile.Visibility = item.Folder ? Visibility.Collapsed : Visibility.Visible;
        if (!item.Folder)
        {
            var rgb = item.IconColor;
            var brush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            Symbol.Text = item.Glyph;
            bool letter = Symbol.Text[0] < 128;
            Symbol.FontFamily = letter ? letters : icons;
            Symbol.FontSize = letter ? Symbol.Text.Length switch { 1 => 13, 2 => 10.5, _ => 8.2 } : 17;
            Symbol.CharacterSpacing = letter && Symbol.Text.Length > 1 ? -20 : 0;
            Symbol.FontWeight = letter ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
            Tile.Background = letter ? brush : null;
            Symbol.Foreground = letter ? new SolidColorBrush(Microsoft.UI.Colors.White) : brush;
            return;
        }

        FolderShape.Fill = item.EmptyFolder == true ? null : FolderShape.Stroke;
        if (item.EmptyFolder != null || item.OriginalPath != null) return;
        // Let recycled rows expire before doing any I/O.
        await Task.Delay(65);
        if (current != generation) return;
        await probes.WaitAsync();
        try
        {
            if (current != generation) return;
            bool empty = await Task.Run(() => FolderUsage.IsEmpty(item.Path));
            if (current == generation && empty) FolderShape.Fill = null;
        }
        finally { probes.Release(); }
    }
}
