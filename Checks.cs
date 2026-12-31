using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;

namespace Luma
{
    sealed partial class App
    {
        public void Preview(Settings sample)
        {
            s = sample;
            s.Current.Usage = new SubscriptionUsage { Total = 100L << 30, Upload = 3L << 30, Download = 22L << 30,
                Expire = DateTimeOffset.Now.AddDays(45).AddHours(1).ToUnixTimeSeconds(), CheckedAt = DateTimeOffset.Now.ToUnixTimeSeconds() };
            var other = Importer.Parse("proxies:\n  - {name: Other, type: socks5, server: 192.0.2.9, port: 1080}");
            other.Name = "备用订阅";
            other.Updated = s.Current.Updated;
            other.Usage = new SubscriptionUsage { Total = 200L << 30, Upload = 15L << 30, Download = 172L << 30,
                Permanent = true, CheckedAt = DateTimeOffset.Now.ToUnixTimeSeconds() };
            s.Profiles.Add(other);
            for (int i = 0; i < 6; i++)
            {
                Navigate(i == 5 ? 0 : i);
                if (i == 0 || i == 5)
                {
                    ShowStatus(i == 5);
                    if (i == 5)
                    {
                        int[] down = { 4,6,4,12,10,14,9,6,8,13,11,24,23,18,21,14,11,15,12,15,26,21,29,31,24,27,23,19,26,30 };
                        int[] up = { 2,3,7,5,7,6,13,11,8,6,10,7,10,23,13,12,7,5,5,9,14,8,7,16,12,10,13,12,18,19 };
                        for (int k=0;k<30;k++) RememberSpeed(new TrafficSample(down[k]*131072L,up[k]*10240L));
                        UpdateSpeed(history.Last());
                        Get<System.Windows.Controls.TextBlock>("Elapsed").Text = "01:23:06";
                    }
                    delays[0] = 42;
                    delays[1] = 87;
                    delays[2] = 135;
                    delays[3] = -1;
                    DrawNodes();
                    var firstTile = tiles[0];
                    SelectTile(0,false);
                    SelectTile(0,true);
                    if (firstTile != tiles[0]) throw new Exception("unexpected rebuild");
                    if (markers[0].Child.Visibility != Visibility.Visible || bars[0].Visibility != Visibility.Visible)
                        throw new Exception("missing selected node marker or latency signal");
                }
                var root = Get<System.Windows.Controls.Grid>("Root");
                root.Background = window.Background;
                var size = new Size(956,688);
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
                var bmp = new RenderTargetBitmap((int)size.Width,(int)size.Height,96,96,PixelFormats.Pbgra32);
                bmp.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var file = File.Create(Path.Combine(Path.GetTempPath(),"LumaCheck" + i + ".png"))) enc.Save(file);
            }
            s.Profiles.Remove(other);
        }

        public bool CheckCancel(Settings sample)
        {
            s = sample;
            Navigate(0);
            Lock(true);
            var progress = Get<System.Windows.Controls.Viewbox>("TestProgress");
            var test = Get<System.Windows.Controls.Button>("Test");
            var frame = new System.Windows.Threading.DispatcherFrame();
            bool ready = false;
            window.Dispatcher.BeginInvoke(new Action(async () => {
                try
                {
                    var work = Measure(false);
                    ready = !sweeping &&
                        progress.Visibility == Visibility.Visible && test.IsEnabled && readings[0].Text == "测速中";
                    test.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await work;
                }
                finally { frame.Continue = false; }
            }));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Lock(false);
            return ready && progress.Visibility == Visibility.Hidden && cancellation == null &&
                readings[0].Text == "—" && (string)test.Content == "全部测速";
        }

        public bool CheckTray()
        {
            window.Opacity = 0;
            window.ShowActivated = false;
            if (!window.ShowInTaskbar || window.Icon == null || Get<System.Windows.Controls.Image>("BrandIcon").Source != window.Icon) return false;
            window.ShowInTaskbar = false;
            SetupTray();
            tray.Icon = null;
            window.Show();
            bool closed = false;
            window.Closed += delegate { closed = true; };
            var free = new TcpListener(IPAddress.Loopback,0);
            free.Start();
            var local = new Settings { Port = ((IPEndPoint)free.LocalEndpoint).Port, SystemProxy = false };
            free.Stop();
            local.Profiles.Add(Importer.Fetch("", "socks://127.0.0.1:1").GetAwaiter().GetResult());
            engine = new Engine();
            busy = true;
            try
            {
                Task.Run(() => engine.Start(local,false)).GetAwaiter().GetResult();
                using (cancellation = new CancellationTokenSource())
                {
                    if (tray.Visible) return false;
                    window.WindowState = WindowState.Minimized;
                    if (!window.IsVisible || tray.Visible || window.WindowState != WindowState.Minimized) return false;
                    window.WindowState = WindowState.Normal;
                    if (!window.IsVisible || tray.Visible) return false;
                    window.Close();
                    if (!tray.Visible || window.IsVisible || closed || cancellation.IsCancellationRequested || !engine.Alive) return false;
                    using (var client = new TcpClient()) client.Connect(IPAddress.Loopback,local.Port);
                    window.Show();
                    window.WindowState = WindowState.Minimized;
                    if (!window.IsVisible || tray.Visible || window.WindowState != WindowState.Minimized || !engine.Alive) return false;
                    window.WindowState = WindowState.Normal;
                    if (!window.IsVisible || tray.Visible || !engine.Alive) return false;
                    window.Close();
                    if (window.IsVisible || !tray.Visible) return false;
                    tray.ContextMenuStrip.Items[tray.ContextMenuStrip.Items.Count - 1].PerformClick();
                    if (!closed || !exiting || !cancellation.IsCancellationRequested || engine != null) return false;
                    var reuse = new TcpListener(IPAddress.Loopback,local.Port);
                    try { reuse.Start(); return true; }
                    finally { reuse.Stop(); }
                }
            }
            finally { if (engine != null) Stop(); }
        }

        public bool CheckLoginTray()
        {
            bool closed = false;
            window.Closed += delegate { closed = true; };
            SetupTray();
            tray.Icon = null;
            new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            HideToTray();
            if (window.IsVisible || !tray.Visible || engine != null) return false;
            tray.ContextMenuStrip.Items[tray.ContextMenuStrip.Items.Count - 1].PerformClick();
            return closed && exiting;
        }

        public bool CheckChart()
        {
            for (int i=0;i<40;i++) RememberSpeed(new TrafficSample(i*16000,i*9500));
            if (history.Count != 30 || history.Peek().Down != 160000) return false;
            UpdateSpeed(history.Last());
            if (Get<System.Windows.Shapes.Path>("DownTrace").Data == null) return false;
            ShowStatus(false);
            return history.Count == 0 && Get<System.Windows.Shapes.Path>("UpTrace").Data == null;
        }

        public bool CheckOnlineAdd(Settings sample)
        {
            s = sample;
            var before = s.Current;
            before.Selected = 1;
            var additional = Importer.Fetch("Extra","socks://192.0.2.12:1080").GetAwaiter().GetResult();
            var existing = engine = new Engine();
            try
            {
                ShowStatus(true);
                Navigate(4);
                SaveProfile(additional, -1);
                var onDisk = Store.Load();
                return engine == existing && s.Current == before && s.Current.Selected == 1 &&
                    delays[0] == 42 && onDisk.Current.Selected == 1 && onDisk.Profiles.Last().Name == "Extra" &&
                    onDisk.Profiles.Last().IsSingle && onDisk.Active == 0 &&
                    Get<System.Windows.Controls.TextBlock>("Indicator").Text == "运行中";
            }
            finally { Stop(); }
        }

        public bool CheckStatus()
        {
            using (var idle = StatusIcon(false))
            using (var active = StatusIcon(true))
            {
                ShowStatus(true);
                bool running = window.Title.Contains("运行中") &&
                    Get<System.Windows.Controls.StackPanel>("Rates").Visibility == Visibility.Visible &&
                    Get<System.Windows.Controls.TextBlock>("Duration").Visibility == Visibility.Visible;
                UpdateSpeed(new TrafficSample(1048576, 0));
                running = running && Get<System.Windows.Controls.TextBlock>("Download").Text == "1 MB/s" &&
                    Get<System.Windows.Controls.TextBlock>("Upload").Text == "0 B/s";
                running = running && Get<System.Windows.Controls.TextBlock>("PowerText").Text == "断开连接" &&
                    Get<System.Windows.Controls.Viewbox>("Veil").Visibility == Visibility.Collapsed;
                ShowStatus(false);
                return running && Get<System.Windows.Controls.TextBlock>("PowerText").Text == "开启代理" &&
                    Get<System.Windows.Controls.Viewbox>("Veil").Visibility == Visibility.Visible && window.Title.Contains("已停止") &&
                    Get<System.Windows.Controls.StackPanel>("Rates").Visibility == Visibility.Collapsed &&
                    Get<System.Windows.Controls.TextBlock>("Download").Text == "—" &&
                    Get<System.Windows.Controls.TextBlock>("Duration").Visibility == Visibility.Collapsed;
            }
        }
    }

    static class Checks
    {
        static int count;
        static void Verify(bool condition, string title)
        {
            if (!condition) throw new Exception(title);
            count++;
            Console.WriteLine("OK " + title);
        }

        static void CheckConfig(Settings s, bool testing)
        {
            var json = Config.Build(s, 19980, "test", testing, new Latency(19981));
            var obj = JObject.Parse(json);
            Verify(obj["inbounds"].Count() == (testing ? 1 : s.Tun ? 3 : 2), "input isolation");
            Verify((string)obj["outbounds"][0]["default"] == "node0", "default selection");
            {
                var input = obj["inbounds"][0];
                var rules = obj["route"]["rules"];
                Verify((string)input["listen"] == "127.0.0.1" && (int)input["listen_port"] == 19981 &&
                    input["users"].Count() == s.Current.Nodes.Count, "isolated authenticated test listener");
                Verify((string)rules[1]["auth_user"] == "node1" && (string)rules[1]["outbound"] == "node1" &&
                    (int)rules[1]["port"] == 443 && (string)rules[s.Current.Nodes.Count]["action"] == "reject", "probe routing before mode and deny other targets");
            }
            if (!testing)
            {
                var route = obj["route"];
                var rules = route["rules"].ToArray();
                int global = Array.FindIndex(rules,r => (string)r["clash_mode"] == "Global");
                Verify(rules.Take(global).Any(r => r["domain_suffix"] != null && (string)r["domain_suffix"][0] == "example.com") &&
                    rules.Take(global).Any(r => r["process_path_regex"] != null), "domain and app priority");
                Verify(route["rule_set"].Count() == 2 && route["rule_set"].All(r => (string)r["type"] == "local" &&
                    !Path.IsPathRooted((string)r["path"])) && rules.Skip(global+1).Count(r => r["rule_set"] != null) == 2,
                    "portable domestic rules follow global mode");
            }
            if (testing) Verify(!obj["route"]["rule_set"].Any() &&
                !obj["route"]["rules"].Any(r => r["process_path_regex"] != null), "no app or domestic override in latency tests");
            using (var p = Process.Start(Engine.Command("check")))
            {
                Engine.Send(p,json);
                var error = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Verify(p.ExitCode == 0, "core check " + error);
            }
        }

        static async Task<Measurement> SimulateHeads(params int[] delays)
        {
            var listener = new TcpListener(IPAddress.Loopback,0);
            listener.Start();
            try
            {
                using (var client = new TcpClient())
                {
                    await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port);
                    using (var server = await listener.AcceptTcpClientAsync())
                    using (var limit = new CancellationTokenSource(4500))
                    using (limit.Token.Register(client.Close))
                    using (limit.Token.Register(server.Close))
                    {
                        var serving = Task.Run(async () => {
                            var stream = server.GetStream();
                            var reader = new StreamReader(stream);
                            foreach (int delay in delays)
                            {
                                string line = await reader.ReadLineAsync();
                                if (line != "HEAD /generate_204 HTTP/1.1") throw new Exception("unexpected request");
                                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                                if (delay < 0) { server.Close(); return; }
                                await Task.Delay(delay);
                                byte[] reply = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: keep-alive\r\n\r\n");
                                await stream.WriteAsync(reply,0,reply.Length);
                            }
                        });
                        var sample = await Latency.Sample(client.GetStream(),Latency.Targets[0],Stopwatch.StartNew(),limit.Token);
                        await serving;
                        return sample;
                    }
                }
            }
            finally { listener.Stop(); }
        }

        static void CheckProxyConflict()
        {
            var occupied = new TcpListener(IPAddress.Loopback,0);
            occupied.Start();
            int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
            try { Verify(Engine.AvailablePort(port) != port, "busy port gets an alternative"); }
            finally { occupied.Stop(); }
            Verify(Engine.AvailablePort(port) == port, "keep available port");
            const string local = "127.0.0.1:7890";
            Verify(SystemProxy.LocalTarget(false,local,null) == null && SystemProxy.LocalTarget(true,local,null) == local, "identify existing local proxy");
            SystemProxy.VerifyTarget(local,local);
            foreach (Action action in new Action[] {
                () => SystemProxy.VerifyTarget(local,null),
                () => SystemProxy.VerifyTarget("localhost:8900",local),
                () => SystemProxy.LocalTarget(true,"proxy.example.org:8080",null),
                () => SystemProxy.LocalTarget(true,"http=127.0.0.1:7890",null),
                () => SystemProxy.LocalTarget(false,null,"https://example.org/proxy.pac")
            })
            {
                try { action(); throw new Exception("unexpected proxy accepted"); }
                catch (InvalidOperationException) { Verify(true, "preserve unapproved proxy settings"); }
            }
        }

        static async Task CheckLatency()
        {
            var steady = await SimulateHeads(180,30);
            Verify(steady.First >= 150 && steady.Reused > 0 && steady.Value == steady.Reused &&
                steady.Confirmed < 0, "second response on same socket, first delay excluded");
            var slow = await SimulateHeads(20,660,85);
            Verify(slow.Reused >= 600 && slow.Confirmed >= 60 && slow.Value == slow.Confirmed &&
                slow.Description.Contains("复测"), "slow second request confirmed without choosing minimum");
            var closed = await SimulateHeads(40,-1);
            Verify(closed.First >= 25 && closed.Value == closed.First && closed.Reused < 0, "keep first when reuse fails");
            using (var cancel = new CancellationTokenSource())
            {
                var completed = new System.Collections.Generic.Dictionary<int,int>();
                await new TestWindow().Run(Enumerable.Range(0,80).ToArray(), async i => {
                    await Task.Delay(1 + (i % 5));
                    return new Measurement(100 + i);
                }, (i,m) => completed.Add(i,m.Value),cancel);
                Verify(completed.Count == 80 && completed.All(p => p.Value == 100 + p.Key), "batch progress keeps every node and measurement");
                int received = 0;
                await new TestWindow().Run(Enumerable.Range(0,80).ToArray(), async i => {
                    await Task.Delay(5,cancel.Token);
                    return new Measurement(10);
                }, (i,m) => { received++; cancel.Cancel(); },cancel);
                Verify(received == 1, "cancel stops publishing queued results");
            }
            var window = new TestWindow();
            Verify(window.Limit == 24, "initial concurrency");
            for (int i=0;i<36;i++) window.Observe(100);
            Verify(window.Limit == 32, "bounded concurrency ramp-up");
            for (int i=0;i<36;i++) window.Observe(Engine.TimedOut);
            Verify(window.Limit == 16, "congestion backoff");
            var listener = new TcpListener(IPAddress.Loopback,0);
            listener.Start();
            try
            {
                var probe = new Latency(((IPEndPoint)listener.LocalEndpoint).Port);
                using (var cancel = new CancellationTokenSource(3000))
                {
                    var pending = probe.Measure(0,Latency.Targets[0],cancel.Token);
                    using (var peer = await listener.AcceptTcpClientAsync())
                    {
                        cancel.Cancel();
                        try { await pending; throw new Exception("cancel ignored"); }
                        catch (OperationCanceledException) { Verify(true,"cancel interrupts blocked connection"); }
                    }
                }
            }
            finally { listener.Stop(); }
        }

        static async Task Loopback()
        {
            var listener = new TcpListener(IPAddress.Loopback,0);
            listener.Start();
            try
            {
                using (var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false, MaxConnectionsPerServer = 12 }))
                {
                    client.BaseAddress = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/");
                    string url = "https://example.org/test";
                    var serve = Task.Run(async () => {
                        for (int i = 0; i < 6; i++)
                        using (var socket = await listener.AcceptTcpClientAsync())
                        using (var stream = socket.GetStream())
                        {
                            byte[] raw = new byte[8192];
                            await stream.ReadAsync(raw,0,raw.Length);
                            byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 12\r\n\r\n{\"delay\":42}");
                            await Task.Delay(15);
                            await stream.WriteAsync(response,0,response.Length);
                        }
                    });
                    var results = await Task.WhenAll(Enumerable.Range(0,6).Select(i => Engine.Probe(client,i,url,CancellationToken.None)));
                    Verify(results.All(ms => ms == 42), "six loopback probes " + string.Join(",",results));
                    await serve;
                    listener.Stop();
                    Verify(await Engine.Probe(client,0,url,CancellationToken.None) == Engine.ApiError, "unreachable endpoint");
                }
            }
            finally { listener.Stop(); }
        }

        static void CheckNodeResolver()
        {
            const string address = "https://resolver.example.org/nodes/query";
            var alternate = Importer.Parse("dns:\n  proxy-server-nameserver: [" + address + "]\nproxies:\n  - {name: Test, type: anytls, server: node.example.org, port: 443, password: sample, sni: certificate.example.org}");
            Verify(alternate.NodeResolver == address && (bool)alternate.Current["tls"]["enabled"], "YAML node DNS / AnyTLS");
            var original = Importer.Parse(@"{""outbounds"":[{""type"":""anytls"",""tag"":""test"",""server"":""node.example.org"",""server_port"":443,""password"":""sample"",""tls"":{""enabled"":true}}]}");
            original.NodeResolver = Importer.MatchResolver(original,alternate);
            Verify(original.NodeResolver == address, "matched endpoint");
            alternate.Current["server_port"] = 1443;
            Verify(Importer.MatchResolver(original,alternate) == "", "reject mismatched endpoint");
            Verify(new[] { "http://public.example.org/", "https://localhost/", "https://127.0.0.1/", "https://user@host.example.org/", "https://host.example.org/#meta" }
                .All(x => Importer.ResolverUri(x) == null), "resolver input limits");
            var cfg = new Settings();
            cfg.Profiles.Add(original);
            foreach (bool testing in new[] { true, false })
            {
                var obj = JObject.Parse(Config.Build(cfg,19091,"test",testing,new Latency(19092)));
                Verify((string)obj.SelectToken("outbounds[2].domain_resolver.server") == "node-dns" &&
                    (string)obj.SelectToken("dns.servers[1].path") == "/nodes/query" &&
                    (string)obj.SelectToken("dns.servers[1].domain_resolver") == "local", "node resolver and bootstrap");
                Verify((string)obj.SelectToken("route.default_domain_resolver") == "local" &&
                    (string)obj.SelectToken("dns.final") == "local" && original.Current["domain_resolver"] == null, "local default unchanged");
            }
            Engine.Validate(cfg);
        }

        static void CheckDomains(Settings settings)
        {
            var entries = Settings.ParseDomains(@"*.Example.com,example.com
*MeTaX*
cdn-*.example.net
regex:^app[0-9]{1,3}\.org$");
            Verify(entries.Length == 4 && entries[1] == "*metax*", "wildcard normalization and regex commas");
            Engine.ValidateRules(new Settings { Domains = entries });
            var rules = Config.DirectRules(entries);
            Verify((string)rules[0]["domain_suffix"][0] == "example.com" &&
                (string)rules[1]["domain_keyword"][0] == "metax" && rules.All(r => (string)r["outbound"] == "direct"), "suffix and keyword exclusions");
            var patterns = rules[2]["domain_regex"];
            Verify(System.Text.RegularExpressions.Regex.IsMatch("cdn-A.example.net",(string)patterns[0]) &&
                !System.Text.RegularExpressions.Regex.IsMatch("cdn-axexample.net",(string)patterns[0]) &&
                System.Text.RegularExpressions.Regex.IsMatch("app123.org",(string)patterns[1]), "anchored wildcard and raw regex");
            try { Engine.ValidateRules(new Settings { Domains = Settings.ParseDomains("regex:foo(?=bar)") }); throw new Exception("invalid regex accepted"); }
            catch (InvalidOperationException) { Verify(true, "reject unsupported regex in sing-box before saving"); }
            try { Settings.ParseDomains("*"); throw new Exception("empty pattern accepted"); }
            catch (FormatException) { Verify(true, "reject bare wildcard"); }
            settings.Domains = entries;
            var route = JObject.Parse(Config.Build(settings,19080,"test",false))["route"]["rules"].ToArray();
            Verify(Array.FindIndex(route,r => r["domain_regex"] != null) < Array.FindIndex(route,r => (string)r["clash_mode"] == "Global") &&
                route.Any(r => r["domain_keyword"] != null), "exclusions before global routing");
        }

        static void CheckDirectRules(Settings settings)
        {
            var old = JObject.Parse(@"{""Domains"":[""*metax*""]}").ToObject<Settings>();
            Verify(old.DomesticDirect && old.DingTalkDirect && old.DirectApps.Length == 0 &&
                old.Domains.Single() == "*metax*", "existing profiles retain domains and get defaults");
            var apps = Settings.ParseApps(" Demo (64).exe\nDEMO (64).exe\nTest+.exe\n");
            Verify(apps.Length == 2 && apps[0] == "Demo (64).exe", "app names deduplicate without losing spaces");
            foreach (string bad in new[] { "C:\\other\\Demo.exe", "*.exe", "not-a-program", "a.exe/b.exe" })
            {
                try { Settings.ParseApps(bad); throw new Exception("invalid application accepted"); }
                catch (FormatException) { Verify(true,"reject invalid app names"); }
            }
            settings.DirectApps = apps;
            Engine.ValidateRules(settings);
            var cfg = JObject.Parse(Config.Build(settings,19080,"test",false));
            var names = cfg["route"]["rules"].Single(r => r["process_path_regex"] != null)["process_path_regex"];
            Verify(names.Count() == 3 && ((string)names[2]).Contains(@"\QTest+.exe\E"), "literal case-insensitive executable matching");
            var disabled = new Settings { DingTalkDirect = false, DomesticDirect = false, Profiles = {settings.Current} };
            cfg = JObject.Parse(Config.Build(disabled,19080,"test",false));
            Verify(!cfg["route"]["rule_set"].Any() && !cfg["route"]["rules"].Any(r => r["process_path_regex"] != null ||
                r["rule_set"] != null), "app and domestic rules can be disabled");
        }

        static async Task CheckTraffic()
        {
            var site = new TcpListener(IPAddress.Loopback,0);
            var free = new TcpListener(IPAddress.Loopback,0);
            site.Start();
            free.Start();
            var settings = new Settings { SystemProxy = false, Port = ((IPEndPoint)free.LocalEndpoint).Port };
            free.Stop();
            settings.Profiles.Add(await Importer.Fetch("", "socks://127.0.0.1:1"));
            var engine = new Engine();
            try
            {
                await engine.Start(settings,false);
                using (var client = new TcpClient())
                {
                    await client.ConnectAsync(IPAddress.Loopback,settings.Port);
                    var stream = client.GetStream();
                    string addr = site.LocalEndpoint.ToString();
                    var request = Encoding.ASCII.GetBytes("CONNECT " + addr + " HTTP/1.1\r\nHost: " + addr + "\r\n\r\n");
                    await stream.WriteAsync(request,0,request.Length);
                    var accept = site.AcceptTcpClientAsync();
                    Verify(await Task.WhenAny(accept,Task.Delay(4000)) == accept,"local proxy connected without system changes");
                    using (var server = await accept)
                    {
                        byte[] buffer = new byte[32768];
                        for (int i=0; i<35; i++)
                        {
                            await server.GetStream().WriteAsync(buffer,0,buffer.Length);
                            await stream.ReadAsync(buffer,0,buffer.Length);
                            var sample = engine.Speed;
                            if (sample != null && sample.Down > 0) break;
                            await Task.Delay(100);
                        }
                        Verify(engine.Speed != null && engine.Speed.Down > 0,"real-time traffic via local sing-box");
                    }
                }
            }
            finally { site.Stop(); engine.Dispose(); }
            Verify(await Task.WhenAny(engine.TrafficReader, Task.Delay(3000)) == engine.TrafficReader,"traffic reader stops with engine");
        }

        static void CheckSocks()
        {
            string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("demo:pass:123")).TrimEnd('=');
            string link = "socks://" + auth + "@node.example.org:5279";
            var p = Importer.Fetch("", " " + link + " ").GetAwaiter().GetResult();
            var n = p.Current;
            Verify(p.IsSingle && p.Name == "node.example.org:5279" && p.Nodes.Count == 1 &&
                (string)n["type"] == "socks" && (string)n["version"] == "5" &&
                (string)n["server"] == "node.example.org" && (int)n["server_port"] == 5279 &&
                (string)n["username"] == "demo" && (string)n["password"] == "pass:123","SOCKS Base64 credentials");
            Verify(p.NodeResolver == "" && Importer.FetchUsage(p.Url).Result == null, "no subscription requests for single nodes");
            Engine.Validate(new Settings { Profiles = { p } });
            var direct = Importer.Fetch("", "SOCKS5://a%40b:p%3As%23@[2001:db8::1]:1080/#Node%201").Result;
            Verify(direct.Name == "Node 1" && IPAddress.Parse((string)direct.Current["server"]).Equals(IPAddress.Parse("2001:db8::1")) &&
                (string)direct.Current["username"] == "a@b" && (string)direct.Current["password"] == "p:s#", "SOCKS5 escaped credentials and IPv6");
            var anon = Importer.Fetch("Local","socks://192.0.2.4:1080").Result;
            Verify(anon.Current["username"] == null && anon.Current["password"] == null &&
                (string)anon.Current["tag"] == "Local", "SOCKS anonymous and custom name");
            string slash = Convert.ToBase64String(Encoding.UTF8.GetBytes("ab?:test"));
            var mixed = Importer.Parse(Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "socks://" + slash + "@example.org:1080\nsocks5://" + slash.Replace('/','_') +
                "@example.org:1081\nsocks://invalid@host:80\ntrojan://sample@example.org:443")));
            Verify(!mixed.IsSingle && mixed.Nodes.Count == 3 && mixed.Skipped == 1 &&
                mixed.Nodes.Take(2).All(node => (string)node["username"] == "ab?"), "mixed subscription, standard and URL-safe Base64");
            foreach (string invalid in new[] { "bad@host:80", "user:secret@:1080", "host", "host:0", "host:65536", "host:1080/path", "host:1080?tls=1" })
            {
                try { Importer.Fetch("", "socks://" + invalid).GetAwaiter().GetResult(); throw new Exception("invalid SOCKS accepted"); }
                catch (FormatException e) { Verify(!e.Message.Contains(invalid), "invalid SOCKS rejected without disclosing input"); }
            }
        }

        static void CheckUsage()
        {
            var usage = new SubscriptionUsage();
            var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
            Verify(usage.Remaining == null && usage.TimeLeft(now) == "未提供","missing usage");
            usage.ReadHeader("Upload=1073741824 ; download = 2147483648; total=10737418240; EXPIRE=1800172800");
            Verify(usage.Remaining == 7L << 30 && SubscriptionUsage.Size(usage.Remaining) == "7 GB","traffic remaining");
            Verify(usage.TimeLeft(now) == "还剩 2 天" && usage.TimeLeft(now.AddDays(2)) == "已到期","expiry boundaries");
            usage.ReadHeader("expire=1800003600000; total=100; upload=bad");
            Verify(usage.TimeLeft(now) == "还剩 1 小时" && usage.Remaining == 0, "milliseconds and exhausted quota");
            var p = Importer.Parse("proxies:\n  - {name: '剩余流量：12.5 GB', type: ss}\n  - {name: '套餐到期：长期有效', type: ss}\n  - {name: Test, type: socks5, server: 192.0.2.7, port: 1080}");
            Verify(p.Nodes.Count == 1 && p.Skipped == 0 && p.Usage.Permanent && p.Usage.Remaining == 13421772800L, "quota labels excluded");
            p.Usage.ReadHeader("upload=1;download=2;total=100");
            Verify(p.Usage.Remaining == 97 && p.Usage.TimeLeft(now) == "长期有效","prefer header bytes, keep explicit permanent label");
            p.Usage = null;
            var selected = p.Current;
            p.Nodes.Insert(0,JObject.FromObject(new { tag = "到期时间：2029-12-13" }));
            p.Selected = 1;
            p.RestoreUsage();
            Verify(p.Nodes.Count == 1 && p.Current == selected && p.Usage.LocalExpiry().StartsWith("2029-12-13"),"migrate labels without changing selected server");
            var results = new System.Collections.Generic.Dictionary<int,int> { {0,0}, {1,42}, {2,Engine.TimedOut} };
            Verify(App.TestQueue(4,results,true).SequenceEqual(new[] {2,3}),"retry only missing and failed nodes");
            Verify(App.TestQueue(4,results,false).Length == 4,"complete test queue");
        }

        [STAThread]
        static int Main()
        {
            try
            {
                Verify(App.Rate(1023L << 20) == "1023 MB/s" && App.Rate(3932160) == "3.75 MB/s", "compact speed labels");
                CheckUsage();
                CheckSocks();
                CheckNodeResolver();
                var s = new Settings();
                s.Domains = Settings.ParseDomains("*.Example.COM\nexample.com，测试.cn");
                Verify(s.Domains.Length == 2 && s.Domains[1].StartsWith("xn--"), "idn / deduplication");
                try { Settings.ParseDomains("https://example.com/a"); throw new Exception("invalid domain accepted"); }
                catch (FormatException) { Verify(true, "bare hosts only"); }
                var p = Importer.Parse("proxies:\n  - {name: 香港 01, server: node.example.org, port: 443, type: trojan, password: sample}\n  - {name: 新加坡 02, server: 192.0.2.1, port: 1234, type: ss, cipher: aes-128-gcm, password: sample}\n  - {type: invalid, port: 0}\n");
                Verify(p.Nodes.Count == 2 && p.Skipped == 1, "yaml");
                string links = "vless://c85b13d1-b1ba-4aab-b2d5-840c4dfed00c@example.org:443?security=tls&type=ws&path=%2Fx#Tokyo\ntrojan://demo@192.0.2.2:443#US\nss://YWVzLTEyOC1nY206cGFzcw@192.0.2.9:443#SS";
                var shares = Importer.Parse(Convert.ToBase64String(Encoding.UTF8.GetBytes(links)));
                Verify(shares.Nodes.Count == 3,"share links");
                p.Nodes.AddRange(shares.Nodes);
                p.Name = "测试订阅";
                p.Updated = "2026-12-17 12:00";
                var native = Importer.Parse(@"{""outbounds"":[{""type"":""direct""},{""type"":""socks"",""tag"":""EU 01"",""server"":""192.0.2.6"",""server_port"":1080}],""inbounds"":[{""type"":""tun""}]}");
                Verify(native.Nodes.Count == 1, "native json, ignore remote inputs");
                p.Nodes.AddRange(native.Nodes);
                s.Profiles.Add(p);
                CheckDomains(s);
                CheckDirectRules(s);
                CheckConfig(s,false);
                s.Tun = true;
                s.Mode = 1;
                CheckConfig(s,false);
                s.Mode = 2;
                CheckConfig(s,true);
                s.Tun = false;
                s.Mode = 0;
                Engine.Validate(s);
                string temp = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
                var startup = new LoginShortcut(Path.Combine(temp,"启动 项"),System.Reflection.Assembly.GetExecutingAssembly().Location);
                Verify(!startup.Enabled,"login default off");
                startup.Set(true);
                Verify(startup.Enabled && File.Exists(startup.FileName),"login shortcut in isolated folder");
                var relocated = new LoginShortcut(Path.Combine(temp,"启动 项"),Path.Combine(temp,"New Folder","Luma.exe"));
                Verify(!relocated.Enabled,"moved copy detects different startup target");
                relocated.Set(true);
                Verify(relocated.Enabled && !startup.Enabled,"relink after migration");
                relocated.Set(false);
                Verify(!File.Exists(startup.FileName),"login shortcut removal");
                Store.Folder = Path.Combine(temp,"source");
                Verify(!Store.Exists && Store.Load().Profiles.Count == 0, "first launch");
                Store.Save(s);
                s.Port = 17893;
                Store.Save(s);
                string other = Path.Combine(temp,"copy");
                Directory.CreateDirectory(other);
                string copy = Path.Combine(other,"profiles.json");
                File.Copy(Path.Combine(Store.Folder,"profiles.json"),copy);
                Store.Folder = other;
                var moved = Store.Load();
                Verify(moved.Port == 17893 && moved.Current.Nodes.Count == 6 && !moved.Tun, "portable reload");
                Verify(moved.DirectApps.SequenceEqual(s.DirectApps) && moved.Domains.SequenceEqual(s.Domains),
                    "app and domain rules survive portable reload");
                s.Port = 17890;
                Loopback().GetAwaiter().GetResult();
                CheckProxyConflict();
                CheckLatency().GetAwaiter().GetResult();
                CheckTraffic().GetAwaiter().GetResult();
                var ui = new App();
                ui.Preview(s);
                Verify(true, "render 5 pages");
                Verify(ui.CheckStatus(), "running and stopped indicators");
                Verify(ui.CheckOnlineAdd(s), "add while running preserves active profile, node and latency");
                Verify(ui.CheckChart(),"last 30 samples only, reset on disconnect");
                Verify(ui.CheckCancel(s),"immediate test feedback and cancel before core launch");
                Verify(ui.CheckTray(),"minimize stays visible, close hides, tray exit releases port");
                Verify(new App().CheckLoginTray(),"hidden login has no connection and exits from tray");
                Console.WriteLine(count + " checks passed");
                return 0;
            }
            catch (Exception e) { Console.WriteLine(e); return 1; }
        }
    }
}
