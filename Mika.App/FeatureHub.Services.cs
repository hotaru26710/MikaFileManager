using Microsoft.UI.Xaml.Controls;
using Mika.Core;
using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace Mika;

internal sealed partial class FeatureHub
{
    ShareHost? host;
    CancellationTokenSource? broadcast;
    async Task Broadcast(Uri uri)
    {
        using var stop = broadcast = new();
        try { await PeerDiscovery.Advertise(IPAddress.Parse(uri.Host),uri.Port,stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) { status.Text = T("发现广播失败") + " " + e.Message; }
        finally { if (broadcast == stop) broadcast = null; }
    }
    RemoteClient? remote;
    string remoteAddress = "";
    void Devices()
    {
        var url = Input(T("HTTPS 地址"),remoteAddress);
        var local = Input(T("本机地址"));
        ButtonFor(T("发现局域网设备"),async ct =>
        {
            rows.Children.Clear();
            var peers = await PeerDiscovery.Listen(IPAddress.Parse(local.Text),ct);
            Line(F("发现 {0} 个设备", peers.Length));
            foreach (var peer in peers) ButtonFor(peer.Name + " · " + peer.Address,_ =>
            {
                url.Text = peer.Address;
                return Task.CompletedTask;
            },rows);
        });
        var code = new PasswordBox { Header=T("配对码") };
        url.TextChanged += (_,_) => code.Password = "";
        fields.Children.Add(code);
        var folder = Input(T("下载目录"),Root);
        var limit = Input(T("限速 (MiB/s)"),"0");
        var search = Input(T("筛选"));
        var current = Input(T("远程路径"));
        RemoteClient Connected() => remote != null && url.Text == remoteAddress ? remote : throw new IOException(T("请先配对当前地址"));
        async Task Receive(RemoteEntry[] items,CancellationToken ct)
        {
            var client = Connected();
            int speed = int.Parse(limit.Text);
            if (speed < 0) throw new IOException(T("请输入非负限速"));
            string dest = folder.Text;
            foreach (var item in items)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long start = -1, last = -200;
                var progress = new Progress<long>(bytes =>
                {
                    if (running == null || ct.IsCancellationRequested || clock.ElapsedMilliseconds-last < 200) return;
                    if (start < 0) start = bytes;
                    last = clock.ElapsedMilliseconds;
                    status.Text = $"{item.Path} · {bytes:N0} B · {(bytes-start)/1048576d/Math.Max(.01,clock.Elapsed.TotalSeconds):F2} MiB/s";
                });
                string target = await client.Download(item.Path,dest,speed,progress,ct);
                Line(T("校验通过 ·") + " " + target);
            }
            status.Text = F("已下载 {0} 项", items.Length);
        }
        async Task Browse(CancellationToken ct)
        {
            rows.Children.Clear();
            var path = current.Text;
            var page = await Connected().List(path,search.Text,ct);
            Line(F("{0} · 剩余 {1:N0} / {2:N0} B", page.Device, page.Free, page.Capacity));
            var selected = new HashSet<RemoteEntry>();
            ButtonFor(T("下载所选"),token =>
            {
                if (selected.Count == 0) throw new IOException(T("请选择文件"));
                return Receive(selected.ToArray(),token);
            },rows);
            if (path.Length != 0) ButtonFor(T("上一级"),async token =>
            {
                current.Text = Path.GetDirectoryName(path) ?? "";
                await Browse(token);
            },rows);
            foreach (var item in page.Entries)
            {
                if (item.Folder) ButtonFor(T("目录 ·") + " " + item.Path,async token =>
                {
                    current.Text = item.Path;
                    search.Text = "";
                    await Browse(token);
                },rows);
                else
                {
                    var check = new CheckBox { Content=$"{item.Path} · {item.Length:N0} B · {item.Modified.ToLocalTime():g}" };
                    check.Checked += (_,_) => selected.Add(item);
                    check.Unchecked += (_,_) => selected.Remove(item);
                    rows.Children.Add(check);
                }
            }
        }
        ButtonFor(T("配对并浏览"),async token =>
        {
            remote?.Dispose();
            remote = null;
            var endpoint = url.Text;
            var client = new RemoteClient(store,new Uri(endpoint));
            try { await client.Pair(code.Password,token); }
            catch { client.Dispose(); throw; }
            finally { code.Password = ""; }
            remote = client;
            remoteAddress = endpoint;
            await Browse(token);
        });
        ButtonFor(T("刷新"),Browse);
        foreach (var task in store.List<PendingDownload>("downloads").Take(30))
            ButtonFor(T("续传 ·") + " " + task.Address + task.RemotePath,token =>
            {
                if (new Uri(url.Text).AbsoluteUri != task.Address) throw new IOException(T("请重新配对原设备"));
                folder.Text = task.Destination;
                return Receive([new(task.RemotePath,false,task.Digest.Length,default)],token);
            });
        ButtonFor(T("断开连接"),_ =>
        {
            remote?.Dispose();
            remote = null;
            rows.Children.Clear();
            return Task.CompletedTask;
        });
    }
    void Sharing()
    {
        fields.Children.Add(Label(T("仅共享本机目录 · 默认只读")));
        var path = Input(T("共享路径"), selection.Single().Path);
        path.IsReadOnly = true;
        var ip = Input(T("IPv4 地址"),"127.0.0.1");
        var port = Input(T("端口"),"8443");
        var thumb = Input(T("证书指纹"));
        var uploads = new CheckBox { Content = T("允许上传") };
        ToolTipService.SetToolTip(uploads, T("关闭共享时清除未接收项"));
        fields.Children.Add(uploads);
        var discover = new CheckBox { Content = T("允许局域网发现") };
        fields.Children.Add(discover);
        ButtonFor(T("开启共享"),async token =>
        {
            if (host != null) throw new IOException(T("请先停止当前共享"));
            using var certs = new X509Store(StoreName.My,StoreLocation.CurrentUser);
            certs.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var cert = certs.Certificates.Find(X509FindType.FindByThumbprint,thumb.Text,true)
                .OfType<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey) ?? throw new IOException(T("没有有效的带私钥证书"));
            host = new(store);
            try
            {
                var code = await host.Start(path.Text,IPAddress.Parse(ip.Text),int.Parse(port.Text),cert,uploads.IsChecked == true);
                Line($"{host.Address}\n{code}");
                if (discover.IsChecked == true) _ = Broadcast(new Uri(host.Address));
            }
            catch { await host.DisposeAsync(); host = null; throw; }
        });
        ButtonFor(T("刷新待接收"),_ =>
        {
            var current = host ?? throw new IOException(T("尚未共享"));
            rows.Children.Clear();
            Line(F("待接收 {0} 项", current.Pending.Length));
            foreach (var upload in current.Pending)
            {
                Line($"{upload.Name} · {upload.Bytes:N0} B · SHA-256 {upload.Hash}");
                ButtonFor(T("接收"),async ct =>
                {
                    var target = await store.Run("远程上传",t => current.Accept(upload,t),ct);
                    Line(T("已接收") + " " + target);
                },rows);
            }
            return Task.CompletedTask;
        });
        ButtonFor(T("停止共享"),async _ =>
        {
            broadcast?.Cancel();
            if (host != null) await host.DisposeAsync();
            host = null;
            rows.Children.Clear();
        });
        if (host != null) Line(T("共享中") + " " + host.Address);
    }

    void Assistant()
    {
        var enable = new CheckBox { Content = "本页启用 AI · 非回环服务会收到问题" };
        fields.Children.Add(enable);
        var url = Input("API Base URL","http://127.0.0.1:11434/v1");
        var model = Input("模型");
        var key = new PasswordBox { Header = "API 密钥 · 默认不保存" };
        fields.Children.Add(key);
        string CredentialId() => "Assistant/" + new Uri(url.Text).AbsoluteUri.TrimEnd('/');
        var useSaved = new CheckBox { Content = "使用当前地址的 Windows 凭据" };
        fields.Children.Add(useSaved);
        url.TextChanged += (_,_) => { key.Password = ""; useSaved.IsChecked = false; };
        ButtonFor("将此地址的密钥保存到 Windows 凭据库",_ =>
        {
            MainWindow.SetAssistantKey(CredentialId(),key.Password);
            key.Password = "";
            useSaved.IsChecked = true;
            return Task.CompletedTask;
        });
        ButtonFor("移除此地址的凭据",_ =>
        {
            MainWindow.SetAssistantKey(CredentialId(),null);
            useSaved.IsChecked = false;
            return Task.CompletedTask;
        });
        var question = Input("问题或检索要求");
        var price = Input("每百万 Token 单价","0");
        var limit = Input("每日请求上限","20");
        fields.Children.Add(Label("仅问答附加 · 最多 8192 字符，可能包含路径与敏感内容"));
        var attach = Select("不附加","选中前两个文件的预览","所选文件元数据","当前目录前 100 项","当前盘容量","所选路径操作记录","上次依赖分析","工作空间名称");
        fields.Children.Add(attach);
        void Stats()
        {
            var stats = store.List<Usage>("usage").Where(u => u.Date == DateOnly.FromDateTime(DateTime.Now)).ToArray();
            Line($"今日 {stats.Length} 次 · 已报告 {stats.Sum(u => (long)u.Tokens)} Token · 估算 {stats.Sum(u => u.Estimate):0.######}");
        }
        Stats();
        async Task Ask(bool structured,CancellationToken token)
        {
            if (enable.IsChecked != true) throw new IOException("请先启用 AI");
            var endpoint = new Uri(url.Text);
            var provider = new AssistantProvider(store,endpoint,model.Text,
                useSaved.IsChecked == true ? MainWindow.ReadKey(CredentialId()) : key.Password,int.Parse(limit.Text),decimal.Parse(price.Text));
            var prompt = question.Text;
            string? content = null;
            if (!structured && attach.SelectedIndex > 0)
            {
                int mode = attach.SelectedIndex;
                attach.SelectedIndex = 0;
                string root = Root;
                var graph = pane.LastGraph;
                content = await store.Run("授权问答数据",ct =>
                {
                    var drive = new DriveInfo(Path.GetPathRoot(root)!);
                    IEnumerable<string> lines = mode switch
                    {
                        1 => selection.Where(f => !f.Folder).Take(2).Select(f =>
                        {
                            var preview = PreviewReader.Read(f.Path,ct);
                            return f.Name + "\n" + preview[..Math.Min(3700,preview.Length)];
                        }),
                        2 => selection.Select(e => $"{e.Name} {e.Size} {e.Date}"),
                        3 => Directory.EnumerateFileSystemEntries(root).Take(100).Select(p => Path.GetFileName(p)),
                        4 => [$"容量 {drive.TotalSize} 剩余 {drive.AvailableFreeSpace} 字节"],
                        5 => store.List<Operation>("history").Where(o => selection.Any(e => o.Path == e.Path)).Take(50)
                            .Select(o => $"{o.Time} {o.Path} {o.Action} {o.Result}"),
                        6 => graph?.Edges.Take(50).Select(e => e.ToString()) ?? [],
                        _ => store.List<CollectionSpace>("spaces").Select(s => s.Name)
                    };
                    return string.Join("\n",lines.Take(100));
                },token);
                if (content.Length == 0) throw new IOException("所选范围没有可附加数据，已取消发送");
            }
            rows.Children.Clear();
            Line(endpoint.IsLoopback ? "本机服务" : "外部服务 " + endpoint.Host);
            var answer = await provider.Ask(prompt,content,structured,token);
            Stats();
            if (!structured) { Line(answer); return; }
            var suggestion = AssistantProvider.Parse(answer);
            var query = suggestion.Query();
            Line($"仅支持后缀与最小大小 · {query} · {suggestion.Action}");
            ButtonFor("用本地索引查询",async ct =>
            {
                var space = new CollectionSpace("AI",Root,query,[],[]);
                Results(await store.Run("AI 查询",t => space.Resolve(store,[],t),ct));
            },rows);
            if (suggestion.Action != "搜索")
                ButtonFor("保存为停用规则 · 在文件自动化中载入并预演",_ =>
                {
                    var name = $"AI {DateTime.Now:yyyyMMdd-HHmmss}";
                    store.Put("rules",name,new Workflow(name,Root,query,suggestion.Action,""));
                    return Task.CompletedTask;
                },rows);
        }
        ButtonFor("生成搜索条件或规则",ct => Ask(true,ct));
        ButtonFor("发送问题",ct => Ask(false,ct));
    }

    void Plugins()
    {
        var path = Input("本地 JSON 清单",selection.FirstOrDefault()?.Path ?? "");
        ButtonFor("安装 · 默认停用",_ =>
        {
            var plugin = FilterPlugin.Read(path.Text);
            if (store.List<InstalledFilter>("plugins").Any(p => p.Manifest.Id == plugin.Id)) throw new IOException("此 ID 已安装");
            store.Put("plugins",plugin.Id,new InstalledFilter(plugin,false));
            Refresh();
            return Task.CompletedTask;
        });
        void Refresh()
        {
            rows.Children.Clear();
            foreach (var p in store.List<InstalledFilter>("plugins").ToArray())
            {
                var m = p.Manifest;
                Line($"{m.Name} {m.Version} · {m.Id} · {m.Author}\n{m.Description}\n权限 filter · 筛选 .{m.Extension}");
                ButtonFor(p.Granted ? "撤销授权" : "授权并启用",_ =>
                {
                    store.Put("plugins",m.Id,p with { Granted = !p.Granted });
                    Refresh();
                    return Task.CompletedTask;
                },rows);
                if (p.Granted) ButtonFor("在当前目录运行",async token =>
                {
                    var scope = Root;
                    Results(await store.Run("插件 " + m.Id,ct => p.Run(scope,store,ct),token));
                },rows);
                ButtonFor("卸载",_ =>
                {
                    store.Put<InstalledFilter?>("plugins",m.Id,null);
                    Refresh();
                    return Task.CompletedTask;
                },rows);
            }
        }
        Refresh();
    }
}
