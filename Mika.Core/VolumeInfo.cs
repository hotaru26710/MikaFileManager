namespace Mika.Core;

public sealed record VolumeInfo(string Root, string Label, long Total, long Free, string? Status = null)
{
    public bool Ready => Total > 0 && Status == null;
    public double Used => Ready ? Math.Clamp(1 - (double)Free / Total, 0, 1) : 0;
    public bool Low => Ready && Used >= .9;
    public string Letter => $"({Root.TrimEnd(Path.DirectorySeparatorChar)})";
    public string Title => $"{Label} {Letter}";
    public string Percent => Ready ? $"{Used:P0} 已用" : "";
    public string Summary => Status ?? (Ready ? $"{(Low ? "空间不足 · " : "")}剩余 {Format(Free)}  /  总计 {Format(Total)}" : "容量不可用");
    public string Accessible => Ready ? $"{Title}，{Summary}，{Percent}" : $"{Title}，{Summary}";

    // As free space runs out the warm end of the gradient expands towards the left.
    public double Redness => Math.Clamp((Used - .26) / .61, 0, 1);
    public double GradientEnd => Math.Clamp((1 - Used) * 3, .12, 1);

    public static string Format(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
        double value = bytes;
        int i = 0;
        while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return $"{value:0.#} {units[i]}";
    }

    public static VolumeInfo Read(string root)
    {
        string label = "驱动器";
        try
        {
            var drive = new DriveInfo(root);
            label = drive.DriveType switch
            {
                DriveType.Fixed => "本地磁盘", DriveType.Network => "网络驱动器",
                DriveType.Removable => "可移动磁盘", DriveType.CDRom => "光盘驱动器", _ => label
            };
            if (drive.IsReady)
            {
                var total = drive.TotalSize;
                var free = drive.AvailableFreeSpace;
                var name = drive.VolumeLabel;
                if (!string.IsNullOrWhiteSpace(name)) label = name;
                return new(root, label, total, free);
            }
        }
        catch (UnauthorizedAccessException) { return new(root, label, 0, 0, "访问受限"); }
        catch (IOException ex) { return new(root, label, 0, 0, ex.Message); }
        return new(root, label, 0, 0, "未就绪");
    }
}
