using System.Diagnostics;
using System.Text;

namespace Mika.Core;

internal static class ArchiveListing
{
    internal static string Executable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "7-Zip", "7z.exe");

    internal static async Task<string> ListAsync(string path, CancellationToken token)
    {
        if (!File.Exists(Executable)) throw new NotSupportedException("预览 7z/RAR 需要本机 Program Files 下的 7-Zip");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = Path.GetDirectoryName(Executable)!,
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardInput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "l", "-slt", "-sccUTF-8", "-bd", "-p" + Guid.NewGuid().ToString("N"), "--", path })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("无法启动归档目录读取器");
        child.StandardInput.Close();
        bool OverLimit()
        {
            try
            {
                child.Refresh();
                return !child.HasExited && child.WorkingSet64 > 256L * 1024 * 1024;
            }
            catch (InvalidOperationException) when (child.HasExited) { return false; }
        }
        try
        {
            var output = new StringBuilder();
            int count = 0;
            bool entries = false;
            while (await child.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                limit.Token.ThrowIfCancellationRequested();
                if (line.StartsWith("----------", StringComparison.Ordinal)) entries = true;
                if (!entries) continue;
                if (line.StartsWith("Path = ", StringComparison.Ordinal))
                {
                    count++;
                    output.AppendLine(line[7..]);
                }
                if (line.StartsWith("Size = ", StringComparison.Ordinal)) output.Append("    ").Append(line[7..]).Append(" B");
                if (line.StartsWith("Packed Size = ", StringComparison.Ordinal))
                    output.AppendLine(line.Length > 14 ? " · 压缩后 " + line[14..] + " B" : " · 压缩大小未知");
                if (count > 5000 || output.Length > 256 * 1024 || OverLimit())
                    throw new InvalidDataException("归档预览资源超限");
            }
            await child.WaitForExitAsync(limit.Token);
            if (child.ExitCode != 0) throw new InvalidDataException("归档损坏、加密或格式不受支持");
            return $"{count} 项\n{output}";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("归档目录读取超时");
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
        }
    }
}
