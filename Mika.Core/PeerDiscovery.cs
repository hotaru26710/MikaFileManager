using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Mika.Core;

public record Peer(string Name,string Address);
public static class PeerDiscovery
{
    const int Port = 48163;
    const string Protocol = "MikaShare/1";
    record Notice(string Protocol,string Name,int Port);

    internal static byte[] Beacon(int port) =>
        JsonSerializer.SerializeToUtf8Bytes(new Notice(Protocol,Environment.MachineName,port));

    internal static Peer? Decode(byte[] data,IPAddress ip)
    {
        if (data.Length > 512 || ip.AddressFamily != AddressFamily.InterNetwork) return null;
        var b = ip.GetAddressBytes();
        if (!(IPAddress.IsLoopback(ip) || b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
            b[0] == 192 && b[1] == 168)) return null;
        try
        {
            var notice = JsonSerializer.Deserialize<Notice>(data);
            if (notice?.Protocol != Protocol || notice.Port is <= 0 or > 65535 ||
                string.IsNullOrWhiteSpace(notice.Name) || notice.Name.Length > 63 ||
                notice.Name.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_'))) return null;
            return new(notice.Name,$"https://{ip}:{notice.Port}/");
        }
        catch (JsonException) { return null; }
    }

    public static async Task Advertise(IPAddress local,int port,CancellationToken token)
    {
        if (IPAddress.IsLoopback(local)) throw new IOException("回环地址不广播");
        using var udp = new UdpClient(new IPEndPoint(local,0)) { EnableBroadcast=true };
        var beacon = Beacon(port);
        var target = new IPEndPoint(IPAddress.Broadcast,Port);
        while (!token.IsCancellationRequested)
        {
            await udp.SendAsync(beacon,target,token);
            await Task.Delay(2000,token);
        }
    }

    public static async Task<Peer[]> Listen(IPAddress local,CancellationToken token)
    {
        if (Decode(Beacon(Port),local) == null || IPAddress.IsLoopback(local))
            throw new IOException("请选择本机私网 IPv4 地址");
        using var udp = new UdpClient(new IPEndPoint(local,Port));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        Dictionary<string,Peer> peers = [];
        try
        {
            while (peers.Count < 50)
            {
                var packet = await udp.ReceiveAsync(deadline.Token);
                if (Decode(packet.Buffer,packet.RemoteEndPoint.Address) is Peer p) peers[p.Address] = p;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return peers.Values.ToArray();
    }
}
