using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Mika.Core;

public sealed partial class ShareHost(PlatformStore store) : IAsyncDisposable
{
    WebApplication? app;
    string? code;
    string? session;
    public string Address => app!.Urls.Single();

    public static string Resolve(string root, string relative)
    {
        if (relative.Length == 0) return root;
        if (relative.Split('/', '\\').Any(s => s is "" or "." or ".." || s.EndsWith('.') ||
            s.EndsWith(' ') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("路径无效");
        string path = Path.GetFullPath(relative, root);
        if (!Versions.Inside(root,path)) throw new IOException("超出共享范围");
        TreeScan.CheckDirectory(Path.GetDirectoryName(path)!);
        if (TreeScan.Unsafe(new FileInfo(path))) throw new IOException("链接或目标不可访问");
        return path;
    }

    public async Task<string> Start(string root, IPAddress ip, int port, X509Certificate2 certificate, bool uploads = false)
    {
        if (app != null) throw new InvalidOperationException("已启动");
        root = LocalFiles.Scope(root);
        TreeScan.CheckDirectory(root);
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4 || !(IPAddress.IsLoopback(ip) || bytes[0] == 10 ||
            bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            root.StartsWith(@"\\") || Directory.GetParent(root) == null ||
            Versions.Inside(root, store.Root) || Versions.Inside(store.Root,root))
            throw new IOException("仅允许私网地址和独立本地子目录");

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => {
            k.Limits.MaxRequestBodySize = 1024;
            k.Listen(ip,port,o => o.UseHttps(certificate));
        });
        var host = builder.Build();
        destination = root;
        uploadNonce = null;
        code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var expires = DateTime.UtcNow.AddMinutes(5);
        long minute = 0;
        int requests = 0;
        host.Use(async (ctx,next) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; frame-ancestors 'none'";
            lock (host)
            {
                var now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;
                if (minute != now) { minute = now; requests = 0; }
                if (++requests > 120) { ctx.Response.StatusCode = 429; return; }
            }
            if (ctx.Request.Path != "/pair" && (session == null || ctx.Request.Cookies["__Host-Mika"] != session))
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync(Page + "<form method=post action=/pair><input name=code type=password placeholder=一次性配对码><button>配对</button></form>");
                return;
            }
            try { await next(ctx); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (ctx.Response.HasStarted) throw;
                ctx.Response.StatusCode = 403;
            }
        });
        host.MapPost("/pair", async (HttpContext ctx) =>
        {
            if (!ctx.Request.HasFormContentType) return Results.BadRequest();
            string supplied = (await ctx.Request.ReadFormAsync())["code"].ToString();
            if (supplied.Length == 0 || DateTime.UtcNow > expires ||
                code == null) return Results.Unauthorized();
            lock (host)
            {
                if (code != supplied) return Results.Unauthorized();
                code = null;
                session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            }
            ctx.Response.Cookies.Append("__Host-Mika", session, new CookieOptions { Secure=true, HttpOnly=true, SameSite=SameSiteMode.Strict, Path="/" });
            store.Log("配对",root,"","远程","成功");
            return Results.Redirect("/");
        });
        if (uploads) host.MapPost("/upload", (Func<HttpContext,Task<IResult>>)Receive);
        host.MapGet("/", async (HttpContext ctx) =>
        {
            TreeScan.CheckDirectory(root);
            string path = Resolve(root,ctx.Request.Query["p"].ToString());
            store.Log("读取",path,"","远程","请求");
            if (!Directory.Exists(path))
            {
                var stream = File.OpenRead(path);
                ctx.Response.RegisterForDispose(stream);
                if (FolderUsage.Inspect(stream.SafeFileHandle).Links != 1 ||
                    !Versions.Inside(root,FinalPath(stream))) return Results.StatusCode(403);
                if (ctx.Request.Query.ContainsKey("digest"))
                    return Results.Json(new RemoteDigest(stream.Length,Convert.ToHexString(
                        await SHA256.HashDataAsync(stream,ctx.RequestAborted))));
                if (ctx.Request.Query.ContainsKey("view") && Media(path) is string type)
                    return Results.File(stream,type,enableRangeProcessing:true);
                return Results.File(stream,"application/octet-stream",Path.GetFileName(path),enableRangeProcessing:true);
            }
            var q = ctx.Request.Query["q"].ToString();
            if (ctx.Request.Query.ContainsKey("list"))
            {
                var drive = new DriveInfo(root);
                var entries = new DirectoryInfo(path).EnumerateFileSystemInfos()
                    .Where(f => !TreeScan.Unsafe(f) && f.Name.Contains(q,StringComparison.OrdinalIgnoreCase))
                    .Take(1000).Select(f => new RemoteEntry(Path.GetRelativePath(root,f.FullName),f is DirectoryInfo,
                        f is FileInfo file ? file.Length : 0,f.LastWriteTimeUtc)).ToArray();
                return Results.Json(new RemotePage(Environment.MachineName,drive.TotalSize,drive.AvailableFreeSpace,entries));
            }
            var items = new DirectoryInfo(path).EnumerateFileSystemInfos()
                .Where(f => !TreeScan.Unsafe(f) && f.Name.Contains(q,StringComparison.OrdinalIgnoreCase)).Take(1000)
                .Select(f =>
                {
                    string url = "/?p=" + Uri.EscapeDataString(Path.GetRelativePath(root,f.FullName));
                    var preview = f is FileInfo && Media(f.Name) != null ? $" <a href='{url}&amp;view=1'>预览</a>" : "";
                    return $"<p><a href='{url}'>{WebUtility.HtmlEncode(f.Name)}</a>{preview}</p>";
                });
            var form = uploads ? UploadForm() : "";
            return Results.Content(Page + form + $"<a href='/'>根目录</a><form><input type=hidden name=p value='{WebUtility.HtmlEncode(ctx.Request.Query["p"])}'><input name=q><button>搜索</button></form>" + string.Concat(items),"text/html; charset=utf-8");
        });
        app = host;
        await host.StartAsync();
        return code!;
    }

    const string Page = "<meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Mika</title>";
    public async ValueTask DisposeAsync()
    {
        if (app == null) return;
        session = code = null;
        await app.StopAsync();
        await app.DisposeAsync();
        app = null;
        foreach (var item in pending.Values) File.Delete(item.Path);
        pending.Clear();
    }

    [System.Runtime.InteropServices.DllImport("kernel32", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        System.Text.StringBuilder path, uint size, uint flags);

    static string FinalPath(FileStream stream)
    {
        var buffer = new System.Text.StringBuilder(32768);
        uint count = GetFinalPathNameByHandleW(stream.SafeFileHandle,buffer,(uint)buffer.Capacity,0);
        if (count == 0 || count >= buffer.Capacity || !buffer.ToString().StartsWith(@"\\?\"))
            throw new IOException("无法确认共享路径");
        return buffer.ToString(4,(int)count-4);
    }
}
