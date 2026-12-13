using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Mika.Core;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace Mika;

internal sealed partial class FeatureHub
{
    void TreeMap(DiskReport report, Func<DiskItem,long> size, string root)
    {
        var groups = report.Files.GroupBy(f => Path.GetRelativePath(root,f.Path).Split(Path.DirectorySeparatorChar) is [var first,.. var rest] && rest.Length > 0
                ? Path.Combine(root,first) : root)
            .Select(g => (Path:g.Key,Bytes:g.Sum(size))).Where(g => g.Bytes > 0)
            .OrderByDescending(g => g.Bytes).Take(12).ToArray();
        if (groups.Length == 0) return;
        Line("一级目录占比 · 前 12 项 · 点击定位");
        var canvas = new Canvas { Width = 300, Height = 180, HorizontalAlignment = HorizontalAlignment.Left };
        double x = 0, y = 0, w = 300, h = 180, remaining = groups.Sum(g => g.Bytes);
        foreach (var g in groups)
        {
            var fraction = g.Bytes / remaining;
            bool vertical = w > h;
            double width = vertical ? w*fraction : w, height = vertical ? h : h*fraction;
            var tile = new Button { Width=width, Height=height, Padding=new Thickness(0),
                Content=new TextBlock { Text=g.Path == root ? "当前层" : Path.GetFileName(g.Path), TextTrimming=TextTrimming.CharacterEllipsis } };
            ToolTipService.SetToolTip(tile,$"{g.Path} · {g.Bytes:N0} B");
            tile.Click += async (_,_) => { if (running == null) { navigate = g.Path; await ApplyNavigation(); } };
            Canvas.SetLeft(tile,x);
            Canvas.SetTop(tile,y);
            canvas.Children.Add(tile);
            if (vertical) { x += width; w -= width; } else { y += height; h -= height; }
            remaining -= g.Bytes;
        }
        rows.Children.Add(canvas);
    }

    record Photo(DiskItem Item, uint Width, uint Height, ulong Hash);
    void Trend(string path)
    {
        var series = store.List<SpaceSample>("space").Where(s => s.Root == path).Take(366).ToArray();
        if (series.Length == 0 || series[0].Capacity <= 0) return;
        var now = series[0];
        double used = Math.Clamp(1-now.Free/(double)now.Capacity,0,1);
        var ring = new ProgressRing { IsIndeterminate=false, Minimum=0, Maximum=100, Value=used*100,
            Width=100, Height=100 };
        var usage = new Button { Content=new Grid { Children={ ring, new TextBlock {
            Text=used.ToString("P0"), VerticalAlignment=VerticalAlignment.Center, HorizontalAlignment=HorizontalAlignment.Center } } } };
        ToolTipService.SetToolTip(usage,"查看磁盘剩余量");
        usage.Click += (_,_) => status.Text = $"剩余 {now.Free:N0} / {now.Capacity:N0} B";
        rows.Children.Add(usage);
        Line($"磁盘使用率 {1-now.Free/(double)now.Capacity:P1}" + (now.Free < now.Capacity/10 ? " · 剩余空间不足 10%" : ""));
        foreach (int days in new[] { 1,7,30 })
        {
            var previous = series.FirstOrDefault(s => s.Time <= now.Time.AddDays(-days));
            if (previous == null) continue;
            var growth = now.Bytes-previous.Bytes;
            Line($"{days} 日对比 · 基准 {previous.Time.LocalDateTime:g} · 增量 {growth:N0} B" +
                (growth > Math.Max(1073741824,previous.Bytes/5) ? " · 增长异常" : ""));
            if (now.DaysLeft(previous) is double estimate) Line($"按磁盘剩余量趋势估算可用 {estimate:N1} 天");
            if (now.Folders != null && previous.Folders != null)
                foreach (var f in now.Folders.Where(f => previous.Folders.ContainsKey(f.Key) && f.Value > previous.Folders[f.Key])
                    .OrderByDescending(f => f.Value-previous.Folders[f.Key]).Take(3))
                    Line($"增长 {f.Value-previous.Folders[f.Key]:N0} B · {f.Key}");
        }
        if (series.Length < 2) { Line("首次记录，暂无趋势"); return; }
        if (now.Large != null && series[1].Large != null)
            foreach (var file in now.Large.Except(series[1].Large!).Take(5)) Line("新进入大文件前百 · " + file);
        var chart = new StackPanel { Orientation=Orientation.Horizontal, Spacing=3 };
        long max = series.Max(s => s.Bytes);
        foreach (var s in series.Take(20).Reverse())
        {
            var bar = new Button { Width=12, MinWidth=0, MinHeight=0, Height=Math.Max(2,80d*s.Bytes/Math.Max(1,max)),
                Padding=new Thickness(0), VerticalAlignment=VerticalAlignment.Bottom };
            ToolTipService.SetToolTip(bar,$"{s.Time.LocalDateTime:g} · {s.Bytes:N0} B");
            bar.Click += (_,_) => status.Text = $"{s.Time.LocalDateTime:g} · {s.Bytes:N0} B";
            chart.Children.Add(bar);
        }
        rows.Children.Add(chart);
    }
    async Task Photos(string path, double threshold, CancellationToken token)
    {
        rows.Children.Clear();
        var report = await store.Run("图片索引",ct => DiskReport.Scan(store,path,ct),token);
        List<Photo> photos = [];
        int failed = 0, pairs = 0;
        foreach (var file in report.Files.Where(f => Path.GetExtension(f.Path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp").Take(1000))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                PreviewReader.Validate(file.Path);
                using var stream = await (await StorageFile.GetFileFromPathAsync(file.Path)).OpenReadAsync();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                if ((long)decoder.PixelWidth * decoder.PixelHeight > 50000000) { failed++; continue; }
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Gray8, BitmapAlphaMode.Ignore,
                    new BitmapTransform { ScaledWidth=9, ScaledHeight=8 },ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
                var photo = new Photo(file,decoder.PixelWidth,decoder.PixelHeight,PhotoHash.Compute(pixels.DetachPixelData()));
                foreach (var other in photos)
                {
                    var score = PhotoHash.Similarity(photo.Hash,other.Hash);
                    if (score < threshold) continue;
                    Line($"感知哈希相似度 {score:P1} · 仅供对比");
                    var pair = new StackPanel { Orientation=Orientation.Horizontal,Spacing=8 };
                    foreach (var p in new[]{other,photo})
                    {
                        var bitmap = new BitmapImage { DecodePixelWidth=144, UriSource=new Uri(p.Item.Path) };
                        var side = new StackPanel { Width=144 };
                        side.Children.Add(new Image { Source=bitmap, Height=100 });
                        side.Children.Add(Label($"{p.Width}×{p.Height} · {p.Item.Bytes:N0} B\n{p.Item.Path}"));
                        pair.Children.Add(side);
                    }
                    rows.Children.Add(pair);
                    if (++pairs == 30) { Line("已达 30 对显示上限"); return; }
                }
                photos.Add(photo);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
            { failed++; }
        }
        Line($"已比较 {photos.Count} 张 · 跳过 {failed} 张 · {pairs} 对候选");
    }
}
