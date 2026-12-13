using Mika.Core;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Mika.Tests;

public partial class PlatformTests
{
    [Fact]
    public async Task DiscoveryDoesNotTrustAdvertisedAddress()
    {
        using var listener = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        using var sender = new System.Net.Sockets.UdpClient();
        using var timeout = new CancellationTokenSource(3000);
        await sender.SendAsync(PeerDiscovery.Beacon(8443),(IPEndPoint)listener.Client.LocalEndPoint!,timeout.Token);
        var packet = await listener.ReceiveAsync(timeout.Token);
        Assert.Equal("https://127.0.0.1:8443/",PeerDiscovery.Decode(packet.Buffer,packet.RemoteEndPoint.Address)?.Address);
        Assert.Null(PeerDiscovery.Decode(packet.Buffer,IPAddress.Parse("203.0.113.1")));
        Assert.Null(PeerDiscovery.Decode([1,2,3],IPAddress.Loopback));
    }
    sealed class Interrupt(CancellationTokenSource source) : IProgress<long>
    {
        public void Report(long value) => source.Cancel();
    }

    [Fact]
    public async Task RemoteResume()
    {
        string dir = Directory.CreateDirectory(Path.Combine(root,"share")).FullName;
        string dest = Directory.CreateDirectory(Path.Combine(root,"dest")).FullName;
        string file = Sample("share/video.bin");
        File.WriteAllBytes(file,RandomNumberGenerator.GetBytes(4*1024*1024));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1),DateTimeOffset.Now.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx),null);
        await using var host = new ShareHost(Store);
        string code = await host.Start(dir,IPAddress.Loopback,0,cert);
        RemoteClient Connect() => new(Store,new(host.Address),new HttpClientHandler {
            ServerCertificateCustomValidationCallback = (_,c,_,_) => c?.Thumbprint==cert.Thumbprint,
            AllowAutoRedirect=false
        });
        using (var first = Connect())
        {
            await first.Pair(code,default);
            var page = await first.List("","video",default);
            Assert.Single(page.Entries);
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                first.Download("video.bin",dest,0,new Interrupt(cancel),cancel.Token));
            Assert.Single(Store.List<PendingDownload>("downloads"));
            Assert.Empty(Directory.GetFiles(dest));
        }
        int port = new Uri(host.Address).Port;
        await host.DisposeAsync();
        code = await host.Start(dir,IPAddress.Loopback,port,cert);
        using var second = Connect();
        await second.Pair(code,default);
        var target = await second.Download("video.bin",dest,0,null,default);
        Assert.Equal(Versions.Hash(file),Versions.Hash(target));
        Assert.Empty(Store.List<PendingDownload>("downloads"));
    }

    [Fact]
    public async Task Loopback()
    {
        string dir = Directory.CreateDirectory(Path.Combine(root,"share")).FullName;
        Sample("share/a.txt");
        Assert.True(CreateHardLinkW(Path.Combine(dir,"link.txt"),Sample("outside.txt"),0));
        Assert.Throws<IOException>(() => ShareHost.Resolve(dir,"../data"));
        Assert.Throws<IOException>(() => ShareHost.Resolve(dir,"a.txt:stream"));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1),DateTimeOffset.Now.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx),null);
        await using var host = new ShareHost(Store);
        string code = await host.Start(dir,IPAddress.Loopback,0,cert,true);
        using var client = new HttpClient(new HttpClientHandler {
            ServerCertificateCustomValidationCallback = (_,c,_,_) => c?.Thumbprint == cert.Thumbprint,
            AllowAutoRedirect = false
        }) { BaseAddress = new(host.Address) };
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync("/")).StatusCode);
        Task<HttpResponseMessage> Pair() => client.PostAsync("/pair",new FormUrlEncodedContent(new Dictionary<string,string>{{"code",code}}));
        Assert.Equal(HttpStatusCode.Redirect,(await Pair()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,(await Pair()).StatusCode);
        string page = await client.GetStringAsync("/");
        Assert.Contains("a.txt",page);
        string nonce = page.Split("name=nonce value='")[1].Split("'")[0];
        using var data = new MultipartFormDataContent();
        data.Add(new StringContent(nonce),"nonce");
        data.Add(new StringContent("payload"),"file","a.txt");
        Assert.Equal(HttpStatusCode.OK,(await client.PostAsync("/upload",data)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsync("/upload",data)).StatusCode);
        var upload = Assert.Single(host.Pending);
        Assert.Equal("abc",File.ReadAllText(Path.Combine(dir,"a.txt")));
        Assert.Equal("payload",File.ReadAllText(host.Accept(upload,default)));
        Assert.Empty(host.Pending);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/?p=link.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/?p=..%2Foutside.txt")).StatusCode);
        client.DefaultRequestHeaders.Range = new(1,null);
        Assert.Equal("bc",await client.GetStringAsync("/?p=a.txt"));
    }
}
