using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace Mika.Core;

public record RemoteEntry(string Path,bool Folder,long Length,DateTime Modified);
public record RemotePage(string Device,long Capacity,long Free,RemoteEntry[] Entries);
public record RemoteDigest(long Length,string Hash);
public record PendingDownload(string Id,string Address,string RemotePath,string Destination,RemoteDigest Digest);

public sealed class RemoteClient : IDisposable
{
    readonly HttpClient client;
    readonly PlatformStore store;
    readonly Uri address;
    public RemoteClient(PlatformStore store,Uri address) : this(store,address,new HttpClientHandler { AllowAutoRedirect=false }) { }

    internal RemoteClient(PlatformStore store,Uri address,HttpMessageHandler handler)
    {
        if (address.Scheme != "https" || address.UserInfo.Length != 0 || address.PathAndQuery != "/" || address.Fragment.Length != 0)
            throw new InvalidDataException("请输入 HTTPS 服务根地址");
        this.store = store;
        this.address = address;
        client = new(handler) { BaseAddress=address, Timeout=TimeSpan.FromMinutes(5), MaxResponseContentBufferSize=4194304 };
    }

    public async Task Pair(string code,CancellationToken token)
    {
        using var body = new FormUrlEncodedContent(new Dictionary<string,string> { ["code"]=code });
        using var result = await client.PostAsync("/pair",body,token);
        if (result.StatusCode != HttpStatusCode.Redirect) throw new IOException("配对失败，检查地址、证书和配对码");
        store.Log("连接",address.Authority,"","远程","已配对");
    }

    public async Task<RemotePage> List(string path,string search,CancellationToken token)
    {
        var page = await client.GetFromJsonAsync<RemotePage>("/?list=1&p="+Uri.EscapeDataString(path)+"&q="+Uri.EscapeDataString(search),token);
        if (page?.Entries == null || page.Entries.Length > 1000 || page.Entries.Any(e => e == null || string.IsNullOrWhiteSpace(e.Path)))
            throw new InvalidDataException("无效目录响应");
        return page;
    }

    public async Task<string> Download(string path,string folder,int limitMiB,IProgress<long>? progress,CancellationToken token)
    {
        folder = LocalFiles.Scope(folder);
        string name = Path.GetFileName(path);
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Versions.Inside(store.Root,folder)) throw new IOException("无效文件名或目标");
        string url = "/?p="+Uri.EscapeDataString(path);
        var digest = await client.GetFromJsonAsync<RemoteDigest>(url+"&digest=1",token);
        if (digest == null || digest.Length < 0 || digest.Hash?.Length != 64 || !digest.Hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("无效文件校验信息");
        string target = Path.Combine(folder,name);
        if (Path.Exists(target)) throw new IOException("目标已存在");
        var task = store.List<PendingDownload>("downloads").FirstOrDefault(d =>
            d.Address == address.AbsoluteUri && d.RemotePath == path && d.Destination == folder && d.Digest == digest)
            ?? new(PlatformStore.NewId(),address.AbsoluteUri,path,folder,digest);
        if (!Guid.TryParseExact(task.Id,"N",out _)) throw new InvalidDataException("无效任务");
        store.Put("downloads",task.Id,task);
        var stage = Directory.CreateDirectory(Path.Combine(store.Root,"downloads",task.Id)).FullName;
        TreeScan.CheckDirectory(stage);
        string part = Path.Combine(stage,"payload.partial");
        if (Path.Exists(part) && (TreeScan.Unsafe(new FileInfo(part)) || FolderUsage.Inspect(part).Links != 1))
            throw new IOException("暂存文件不安全");
        await using (var output = new FileStream(part,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
        {
            if (output.Length > digest.Length) throw new IOException("暂存数据长度异常");
            output.Position = output.Length;
            long start = output.Position;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            byte[] buffer = new byte[262144];
            int retries = 0;
            while (output.Position < digest.Length)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get,url);
                    request.Headers.Range = new(output.Position,null);
                    using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
                    var range = response.Content.Headers.ContentRange;
                    if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != output.Position ||
                        range.Length != digest.Length) throw new InvalidDataException("远端版本或续传范围无效");
                    await using var input = await response.Content.ReadAsStreamAsync(token);
                    while (output.Position < digest.Length)
                    {
                        int n = await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,digest.Length-output.Position)),token);
                        if (n == 0) throw new EndOfStreamException();
                        await output.WriteAsync(buffer.AsMemory(0,n),token);
                        progress?.Report(output.Position);
                        if (limitMiB > 0)
                        {
                            double delay = (output.Position-start)/(1048576d*limitMiB)-clock.Elapsed.TotalSeconds;
                            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay),token);
                        }
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or HttpIOException or EndOfStreamException && retries < 2)
                { await Task.Delay(500 * ++retries,token); }
            }
            output.Position = 0;
            if (Convert.ToHexString(await SHA256.HashDataAsync(output,token)) != digest.Hash)
            {
                output.SetLength(0);
                throw new InvalidDataException("下载校验失败，已清空损坏的暂存");
            }
        }
        token.ThrowIfCancellationRequested();
        string ready = Path.Combine(stage,name);
        if (ready.Equals(part,StringComparison.OrdinalIgnoreCase)) throw new IOException("与内部暂存名冲突");
        File.Move(part,ready);
        try
        {
            File.WriteAllText(ready+":Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");
            var job = new TransferJob(new(ready,folder,false,Conflict.Skip,true,0));
            using var registration = token.Register(job.Cancellation.Cancel);
            await Task.Run(job.Copy,token);
            if (job.Done != 1) throw new IOException("下载落盘失败或目标冲突 " + string.Join(", ",job.Errors));
        }
        catch { File.Move(ready,part); throw; }
        store.Log("下载",path,target,"远程","成功",digest.Hash);
        File.Delete(ready);
        Directory.Delete(stage);
        store.Put<PendingDownload?>("downloads",task.Id,null);
        return target;
    }

    public void Dispose() => client.Dispose();
}
