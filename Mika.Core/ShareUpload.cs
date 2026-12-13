using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Mika.Core;

public sealed partial class ShareHost
{
    public record Upload(string Path, string Name, long Bytes, string Hash);
    readonly ConcurrentDictionary<string,Upload> pending = new();
    readonly SemaphoreSlim receiving = new(1);
    string? uploadNonce;
    string destination = "";
    public Upload[] Pending => pending.Values.ToArray();

    static string? Media(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg",
        ".mp4" => "video/mp4", ".webm" => "video/webm", _ => null
    };

    string UploadForm()
    {
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Interlocked.Exchange(ref uploadNonce,nonce);
        return $"<form method=post action='/upload' enctype='multipart/form-data'><input type=hidden name=nonce value='{nonce}'><input type=file name=file required><button>上传至电脑待确认区（32 MiB 内）</button></form>";
    }

    async Task<IResult> Receive(HttpContext ctx)
    {
        if (!ctx.Request.HasFormContentType || pending.Count >= 5 || !receiving.Wait(0)) return Results.StatusCode(429);
        try
        {
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 33554432;
            var data = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            string? nonce = Interlocked.Exchange(ref uploadNonce,null);
            if (nonce == null || data["nonce"].ToString() != nonce || data.Files.Count != 1)
                return Results.BadRequest();
            var file = data.Files[0];
            string ext = Media(file.FileName) != null ? Path.GetExtension(file.FileName).ToLowerInvariant() : ".bin";
            string folder = Directory.CreateDirectory(Path.Combine(store.Root,"incoming")).FullName;
            TreeScan.CheckDirectory(folder);
            string path = Path.Combine(folder,PlatformStore.NewId()+ext);
            await using var output = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            try
            {
                await file.CopyToAsync(output,ctx.RequestAborted);
                await output.DisposeAsync();
                string hash = Versions.Hash(path);
                store.Log("上传待确认",path,destination,"远程","已暂存",hash);
                pending[path] = new(path,Path.GetFileName(file.FileName),file.Length,hash);
                return Results.Text("已暂存，等待电脑确认。SHA-256 " + hash);
            }
            catch
            {
                await output.DisposeAsync();
                File.Delete(path);
                throw;
            }
        }
        finally { receiving.Release(); }
    }

    public string Accept(Upload item,CancellationToken token)
    {
        if (!pending.TryGetValue(item.Path,out var actual) || item != actual || Versions.Hash(actual.Path) != actual.Hash)
            throw new IOException("上传不存在或内容已变化");
        LocalFiles.Scope(destination);
        var job = new TransferJob(new(item.Path,destination,false,Conflict.Skip,true,0));
        using var registration = token.Register(job.Cancellation.Cancel);
        job.Copy();
        if (job.Done != 1 || job.Errors.Count != 0) throw new IOException("冲突或复制失败 " + string.Join(", ",job.Errors));
        var target = Path.Combine(destination,Path.GetFileName(item.Path));
        store.Log("接收",item.Path,target,"远程","已确认",item.Hash);
        File.Delete(item.Path);
        pending.TryRemove(item.Path,out _);
        return target;
    }
}
