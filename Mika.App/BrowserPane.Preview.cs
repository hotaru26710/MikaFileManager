using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Mika.Core;
using System.Text.RegularExpressions;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;

namespace Mika;

public sealed partial class BrowserPane
{
    readonly Dictionary<string, BitmapImage> posters = [];
    Border? preview;
    Window? floating;
    bool pinned;
    CancellationTokenSource? loading;
    readonly List<IDisposable> resources = [];

    void ReleaseContent()
    {
        loading?.Cancel();
        loading?.Dispose();
        loading = null;
        foreach (var item in resources.AsEnumerable().Reverse()) item.Dispose();
        resources.Clear();
    }

    void ClosePreview()
    {
        ReleaseContent();
        if (preview != null) Root.Children.Remove(preview);
        preview = null;
        var window = floating;
        floating = null;
        window?.Close();
        pinned = false;
    }

    bool PreviewKey(VirtualKey key, bool repeat)
    {
        if (key == VirtualKey.Space && Files.SelectedItem is Entry)
        {
            if (!repeat)
            {
                if (preview != null || floating != null) ClosePreview();
                else OpenPreview();
            }
            return true;
        }
        if (preview == null && floating == null) return false;
        if (key == VirtualKey.Escape) { ClosePreview(); return true; }
        if (key is VirtualKey.Left or VirtualKey.Right)
        {
            Step(key == VirtualKey.Right ? 1 : -1);
            return true;
        }
        return false;
    }

    void Step(int offset)
    {
        if (Files.Items.Count == 0) return;
        int i = Math.Clamp(Files.SelectedIndex + offset, 0, Files.Items.Count - 1);
        Files.SelectedItems.Clear();
        Files.SelectedIndex = i;
        Files.ScrollIntoView(Files.SelectedItem);
    }

    void OpenPreview()
    {
        if (preview == null && floating == null)
        {
            preview = new Border { Background = Root.Background, Padding = new Thickness(12),
                BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray) };
            Grid.SetRowSpan(preview, 2);
            Root.Children.Add(preview);
        }
        RenderPreview();
    }

    static Button Tool(Panel panel, string name, Action action)
    {
        var button = new Button { Content = name, Padding = new Thickness(8, 4, 8, 4) };
        button.Click += (_, _) => action();
        panel.Children.Add(button);
        return button;
    }

    async void RenderPreview()
    {
        if (preview == null && floating == null) return;
        ReleaseContent();
        loading = new();
        var token = loading.Token;
        var layout = new Grid { RowSpacing = 6, RequestedTheme = Root.ActualTheme };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new());
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 3 };
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch, Content = "正在加载…" };
        foreach (var child in new FrameworkElement[] { buttons, options, host, info })
        {
            Grid.SetRow(child, layout.Children.Count);
            layout.Children.Add(child);
        }
        Tool(buttons, "←", () => Step(-1));
        Tool(buttons, "→", () => Step(1));
        if (floating == null)
        {
            Tool(buttons, pinned ? "展开" : "固定侧栏", () => { pinned = !pinned; RenderPreview(); });
            Tool(buttons, "独立窗口", () =>
            {
                ClosePreview();
                var window = floating = new Window { Title = "Mika · 预览" };
                window.Closed += (_, _) => { if (floating == window) { floating = null; ReleaseContent(); } };
                RenderPreview();
                window.Activate();
            });
            preview!.HorizontalAlignment = pinned ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            preview.Width = pinned ? Math.Min(390, Root.ActualWidth) : double.NaN;
            preview.Margin = pinned ? new Thickness(0) : new Thickness(24);
            preview.Child = layout;
        }
        else
        {
            layout.PreviewKeyDown += (_, e) => e.Handled = PreviewKey(e.Key, e.KeyStatus.WasKeyDown);
            floating.Content = layout;
        }
        Tool(buttons, "关闭", ClosePreview);
        if (Files.SelectedItem is not Entry { Folder: false } item) { host.Content = "请选择文件"; return; }
        info.Text = $"{item.Name}   {item.Size}   {item.Date}";
        try
        {
            await Task.Delay(110, token);
            await Task.Run(() => PreviewReader.Validate(item.Path), token);
            token.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(item.Path).ToLowerInvariant();
            if (ext is ".obj" or ".stl" or ".gltf" or ".glb")
            {
                var faces = await Task.Run(() => MeshReader.Read(item.Path, token), token);
                token.ThrowIfCancellationRequested();
                ShowMesh(faces, host, options);
                return;
            }
            bool picture = ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".ico" or ".tif" or ".tiff";
            bool media = ext is ".mp4" or ".mov" or ".mkv" or ".avi" or ".wmv" or ".mp3" or ".flac" or ".m4a" or ".wav" or ".aac";
            if (!picture && !media && ext != ".pdf")
            {
                var value = await Task.Run(() => PreviewReader.Read(item.Path, token), token);
                token.ThrowIfCancellationRequested();
                var block = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                if (PreviewReader.Code.Contains(ext) || ext is ".md" or ".markdown")
                {
                    bool code = PreviewReader.Code.Contains(ext);
                    if (code) block.FontFamily = new FontFamily("Consolas");
                    var accent = new SolidColorBrush(new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent));
                    int line = 0;
                    foreach (var raw in value.Split('\n'))
                    {
                        if (++line > 1000) { block.Inlines.Add(new Run { Text = "…仅显示前 1000 行" }); break; }
                        var content = raw.TrimEnd('\r');
                        if (!code)
                        {
                            bool heading = content.StartsWith('#');
                            block.Inlines.Add(new Run { Text = (heading ? content.TrimStart('#', ' ') : content) + "\n",
                                FontSize = heading ? 21 : 14 });
                            continue;
                        }
                        block.Inlines.Add(new Run { Text = $"{line,4}  ", Foreground = accent });
                        int pos = 0;
                        foreach (Match m in Regex.Matches(content, """\b(?:if|else|for|class|using|return|function|import|def|const|let|public|private|true|false|null)\b|"[^"]*"|//.*""").Take(16))
                        {
                            block.Inlines.Add(new Run { Text = content[pos..m.Index] });
                            block.Inlines.Add(new Run { Text = m.Value, Foreground = accent });
                            pos = m.Index + m.Length;
                        }
                        block.Inlines.Add(new Run { Text = content[pos..] + "\n" });
                    }
                }
                else block.Text = value;
                host.Content = new ScrollViewer { Content = block };
                return;
            }
            var file = await StorageFile.GetFileFromPathAsync(item.Path);
            var stream = await file.OpenReadAsync();
            if (token.IsCancellationRequested) { stream.Dispose(); return; }
            resources.Add(stream);
            if (media)
            {
                var player = new Windows.Media.Playback.MediaPlayer { AutoPlay = false };
                var source = MediaSource.CreateFromStream(stream, file.ContentType);
                resources.Add(source);
                resources.Add(player);
                player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!token.IsCancellationRequested) info.Text += $" · {player.PlaybackSession.NaturalDuration:g} · {player.PlaybackSession.NaturalVideoWidth}×{player.PlaybackSession.NaturalVideoHeight}";
                });
                player.MediaFailed += (_, e) => DispatcherQueue.TryEnqueue(() => { if (!token.IsCancellationRequested) host.Content = "解码失败：" + e.ErrorMessage; });
                var element = new MediaPlayerElement { AreTransportControlsEnabled = true };
                element.SetMediaPlayer(player);
                host.Content = element;
                player.Source = source;
                try
                {
                    var key = item.Path + "|" + item.Modified?.Ticks + "|" + item.Bytes;
                    if (!posters.TryGetValue(key, out var poster))
                    {
                        using var thumbnail = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.VideosView, 320);
                        if (thumbnail == null || token.IsCancellationRequested) return;
                        poster = new BitmapImage { DecodePixelWidth = 320 };
                        await poster.SetSourceAsync(thumbnail);
                        if (token.IsCancellationRequested) return;
                        if (posters.Count >= 12) posters.Remove(posters.Keys.First());
                        posters[key] = poster;
                    }
                    element.PosterSource = poster;
                }
                catch (Exception ex) { if (!token.IsCancellationRequested) info.Text += " · 缩略图不可用：" + ex.Message; }
                return;
            }
            if (stream.Size > 128 * 1024 * 1024) throw new InvalidDataException("图片或 PDF 超过 128 MiB");
            var view = new Image { Stretch = Stretch.Uniform, RenderTransformOrigin = new(.5, .5) };
            var scroll = new ScrollViewer { Content = view, ZoomMode = ZoomMode.Enabled, MinZoomFactor = .1f, MaxZoomFactor = 8,
                HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            host.Content = scroll;
            Tool(options, "−", () => scroll.ChangeView(null, null, Math.Max(.1f, scroll.ZoomFactor / 1.25f)));
            Tool(options, "+", () => scroll.ChangeView(null, null, Math.Min(8, scroll.ZoomFactor * 1.25f)));
            Tool(options, "适应", () => { view.Width = Math.Max(1, host.ActualWidth - 12); scroll.ChangeView(0, 0, 1); });
            if (picture)
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                token.ThrowIfCancellationRequested();
                if ((ulong)decoder.PixelWidth * decoder.PixelHeight > 40000000) throw new InvalidDataException("图片像素超限");
                info.Text += $" · {decoder.PixelWidth}×{decoder.PixelHeight}";
                try
                {
                    var metadata = await decoder.BitmapProperties.GetPropertiesAsync(new[] {
                        "System.Photo.CameraManufacturer", "System.Photo.CameraModel", "System.Photo.DateTaken", "System.Photo.ISOSpeed" });
                    if (token.IsCancellationRequested) return;
                    info.Text += " " + string.Join(" · ", metadata.Values.Select(x => x.Value).Where(x => x != null));
                }
                catch (Exception ex) { if (!token.IsCancellationRequested) info.Text += " · EXIF 不可用：" + ex.Message; }
                var bitmap = new BitmapImage { DecodePixelWidth = (int)Math.Min(decoder.PixelWidth, 4096) };
                stream.Seek(0);
                await bitmap.SetSourceAsync(stream);
                token.ThrowIfCancellationRequested();
                view.Source = bitmap;
                var rotate = new RotateTransform();
                view.RenderTransform = rotate;
                Tool(options, "旋转", () => rotate.Angle += 90);
                Tool(options, "原始", () => { view.Width = decoder.PixelWidth; scroll.ChangeView(0, 0, 1); });
            }
            else
            {
                var pdf = await PdfDocument.LoadFromStreamAsync(stream);
                token.ThrowIfCancellationRequested();
                uint page = 0;
                bool rendering = false;
                async void Draw(int delta)
                {
                    if (rendering || token.IsCancellationRequested || page + delta < 0 || page + delta >= pdf.PageCount) return;
                    rendering = true;
                    try
                    {
                        page = (uint)(page + delta);
                        using var current = pdf.GetPage(page);
                        using var memory = new InMemoryRandomAccessStream();
                        double ratio = current.Size.Height / current.Size.Width;
                        if (ratio is < .05 or > 20 || !double.IsFinite(ratio)) throw new InvalidDataException("异常页面尺寸");
                        await current.RenderToStreamAsync(memory, new PdfPageRenderOptions { DestinationWidth = (uint)Math.Min(1600, 2400 / ratio) });
                        memory.Seek(0);
                        var bitmap = new BitmapImage();
                        await bitmap.SetSourceAsync(memory);
                        if (token.IsCancellationRequested) return;
                        view.Source = bitmap;
                        info.Text = $"{item.Name} · {page + 1}/{pdf.PageCount}";
                    }
                    catch (Exception ex) { if (!token.IsCancellationRequested) info.Text = ex.Message; }
                    finally { rendering = false; }
                }
                Tool(options, "上一页", () => Draw(-1));
                Tool(options, "下一页", () => Draw(1));
                Draw(0);
            }
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) host.Content = "预览不可用 · " + ex.Message; }
    }
}
