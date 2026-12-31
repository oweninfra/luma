using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Luma
{
    static class Config
    {
        internal static JArray DirectRules(string[] domains)
        {
            var suffix = new JArray();
            var keyword = new JArray();
            var pattern = new JArray();
            foreach (string item in domains)
            {
                if (item.StartsWith("regex:",StringComparison.Ordinal)) pattern.Add("(?i)" + item.Substring(6));
                else if (!item.Contains("*")) suffix.Add(item);
                else if (Regex.IsMatch(item, @"^\*[^*]+\*$")) keyword.Add(item.Trim('*'));
                else pattern.Add("(?i)^" + Regex.Escape(item).Replace(@"\*", ".*") + "$");
            }
            var result = new JArray();
            if (suffix.Count > 0) result.Add(new JObject { {"domain_suffix",suffix}, {"outbound","direct"} });
            if (keyword.Count > 0) result.Add(new JObject { {"domain_keyword",keyword}, {"outbound","direct"} });
            if (pattern.Count > 0) result.Add(new JObject { {"domain_regex",pattern}, {"outbound","direct"} });
            return result;
        }

        internal static void AddDirectApps(JArray rules, Settings settings)
        {
            var patterns = new JArray();
            if (settings.DingTalkDirect) patterns.Add(@"(?i)(^|[\\/])[a-z0-9_-]*dingtalk\.exe$");
            foreach (string name in settings.DirectApps)
                patterns.Add(@"(?i)(^|[\\/])\Q" + name + @"\E$");
            if (patterns.Count > 0)
                rules.Add(new JObject { {"process_path_regex",patterns}, {"outbound","direct"} });
        }

        internal static void AddDomestic(JArray rules, JArray sets, bool enabled)
        {
            if (!enabled) return;
            foreach (var tag in new[] { "geosite-cn", "geoip-cn" })
            {
                string file = tag + ".srs";
                if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,file)))
                    throw new InvalidOperationException("缺少 " + file + "，请从便携包恢复规则库，或关闭国内直连。");
                sets.Add(JObject.FromObject(new { type = "local", tag, format = "binary", path = file }));
                rules.Add(JObject.FromObject(new { rule_set = tag, outbound = "direct" }));
            }
        }

        public static readonly string[] Modes = { "Rule", "Global", "Direct" };
        public static string Build(Settings s, int api, string secret, bool testing, Latency latency = null)
        {
            var nodes = s.Current.Nodes;
            var resolver = Importer.ResolverUri(s.Current.NodeResolver);
            var dns = new JArray(JObject.FromObject(new { type = "local", tag = "local" }));
            if (resolver != null)
                dns.Add(JObject.FromObject(new {
                    type = "https", tag = "node-dns", server = resolver.IdnHost,
                    path = resolver.AbsolutePath, domain_resolver = "local"
                }));
            string[] tags = Enumerable.Range(0, nodes.Count).Select(i => "node" + i).ToArray();
            var exits = JArray.FromObject(new object[] {
                new { type = "selector", tag = "chosen", outbounds = tags, @default = tags[s.Current.Selected], interrupt_exist_connections = true },
                new { type = "direct", tag = "direct" }
            });
            for (int i = 0; i < tags.Length; i++)
            {
                var node = nodes[i].DeepClone();
                node["tag"] = tags[i];
                if (resolver != null && Uri.CheckHostName((string)node["server"]) == UriHostNameType.Dns)
                    node["domain_resolver"] = JObject.FromObject(new { server = "node-dns", strategy = "prefer_ipv4" });
                exits.Add(node);
            }
            var rules = new JArray();
            var inputs = new JArray();
            if (testing && latency == null) throw new ArgumentNullException("latency");
            if (latency != null)
            {
                inputs.Add(JObject.FromObject(new {
                    type = "http", tag = "probe", listen = "127.0.0.1", listen_port = latency.Port,
                    users = tags.Select(tag => new { username = tag, password = latency.Password }).ToArray()
                }));
                var targets = Latency.Targets.Select(t => t.Host).ToArray();
                foreach (string tag in tags)
                    rules.Add(JObject.FromObject(new {
                        inbound = "probe", auth_user = tag, domain = targets, port = 443, outbound = tag
                    }));
                rules.Add(JObject.FromObject(new { inbound = "probe", action = "reject" }));
            }
            bool tun = s.Tun && !testing;
            var sets = new JArray();
            if (!testing)
            {
                rules.Add(JObject.FromObject(new { clash_mode = "Direct", outbound = "direct" }));
                rules.Add(JObject.FromObject(new { ip_is_private = true, outbound = "direct" }));
                AddDirectApps(rules,s);
                if (tun) rules.Add(JObject.FromObject(new { action = "sniff", timeout = "300ms" }));
                foreach (var rule in DirectRules(s.Domains)) rules.Add(rule);
                rules.Add(JObject.FromObject(new { clash_mode = "Global", outbound = "chosen" }));
                rules.Add(JObject.FromObject(new { domain_suffix = new[] { "cn", "local", "lan", "localhost" }, outbound = "direct" }));
                AddDomestic(rules,sets,s.DomesticDirect);
            }
            var inbound = new { type = "mixed", listen = "127.0.0.1", listen_port = s.Port };
            if (!testing) inputs.Add(JObject.FromObject(inbound));
            if (tun) inputs.Add(JObject.FromObject(new {
                type = "tun", interface_name = "Luma", auto_route = true, dns_mode = "disabled",
                address = new[] { "172.29.253.1/30", "fdce:4175:9d92::1/126" },
                route_exclude_address = new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7" }
            }));
            return JsonConvert.SerializeObject(new {
                log = new { level = "error" },
                dns = new { servers = dns, final = "local" },
                inbounds = inputs,
                outbounds = exits,
                route = new { auto_detect_interface = tun, rules, rule_set = sets, final = "chosen", default_domain_resolver = "local" },
                experimental = new { clash_api = new { external_controller = "127.0.0.1:" + api, secret, default_mode = Modes[s.Mode] } }
            });
        }
    }

    static class SystemProxy
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        static readonly string Journal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LumaProxy", "restore.json");
        public static bool Pending { get { return File.Exists(Journal); } }

        internal static string LocalTarget(bool enabled, string server, string pac)
        {
            if (!string.IsNullOrEmpty(pac))
                throw new InvalidOperationException("Windows 已使用 PAC，已保留原设置。可选择「仅本地」。");
            if (!enabled) return null;
            int port;
            if (server == null || !Regex.IsMatch(server,@"^(127\.0\.0\.1|localhost):[0-9]{1,5}$",RegexOptions.IgnoreCase) ||
                !int.TryParse(server.Split(':')[1],out port) || port < 1 || port > 65535)
                throw new InvalidOperationException("已有非本地或分协议系统代理，已保留原设置。可选择「仅本地」。");
            return server;
        }

        static string ReadTarget(RegistryKey key)
        {
            if (key == null) throw new IOException("无法读取 Windows 系统代理。");
            return LocalTarget(Convert.ToInt32(key.GetValue("ProxyEnable",0)) != 0,
                key.GetValue("ProxyServer") as string, key.GetValue("AutoConfigURL") as string);
        }

        public static string Current()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Key)) return ReadTarget(key);
        }

        internal static void VerifyTarget(string current, string approved)
        {
            if (current != approved)
                throw new InvalidOperationException("系统代理已变更，请重新连接。原设置未被覆盖。");
        }

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr handle, int option, IntPtr buffer, int size);

        static void Notify()
        {
            InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
        }

        public static void Apply(int port, string approved, ref bool ownsProxy)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Key, true))
            {
                VerifyTarget(ReadTarget(key),approved);
                var target = "127.0.0.1:" + port;
                Directory.CreateDirectory(Path.GetDirectoryName(Journal));
                File.WriteAllText(Journal, JsonConvert.SerializeObject(new {
                    target, previous = key.GetValue("ProxyServer"), enabled = key.GetValue("ProxyEnable")
                }));
                ownsProxy = true;
                key.SetValue("ProxyServer", target);
                key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                Notify();
            }
        }

        public static void Restore()
        {
            if (!File.Exists(Journal)) return;
            var j = JObject.Parse(File.ReadAllText(Journal));
            using (var key = Registry.CurrentUser.OpenSubKey(Key, true))
            {
                if (key == null) throw new IOException("系统代理设置不可用。");
                if (Equals(key.GetValue("ProxyServer"), (string)j["target"]) && Convert.ToInt32(key.GetValue("ProxyEnable",0)) != 0)
                {
                    if (j["enabled"].Type == JTokenType.Null) key.DeleteValue("ProxyEnable", false);
                    else key.SetValue("ProxyEnable", (int)j["enabled"], RegistryValueKind.DWord);
                    if (j["previous"].Type == JTokenType.Null) key.DeleteValue("ProxyServer", false);
                    else key.SetValue("ProxyServer", (string)j["previous"]);
                    Notify();
                }
            }
            File.Delete(Journal);
        }
    }

    sealed class TrafficSample
    {
        public readonly long Down, Up;
        readonly long stamp = Stopwatch.GetTimestamp();
        public bool Fresh { get { return Stopwatch.GetTimestamp() - stamp < 4 * Stopwatch.Frequency; } }
        public TrafficSample(long down, long up) { Down = down; Up = up; }
    }

    sealed class Engine : IDisposable
    {
        public static readonly string Exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sing-box.exe");
        Process child;
        HttpClient api;
        CancellationTokenSource traffic;
        internal Task TrafficReader { get; private set; }
        volatile TrafficSample latest;
        public TrafficSample Speed { get { var sample = latest; return sample != null && sample.Fresh ? sample : null; } }
        IntPtr job;
        bool ownsProxy;
        string[] servers;
        bool usesNodeResolver;
        Latency latency;
        public bool Alive { get { return child != null && !child.HasExited; } }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")]
        static extern bool SetInformationJobObject(IntPtr job, int kind, byte[] limits, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        internal static int AvailablePort(int requested)
        {
            foreach (int port in new[] { requested, 17890 }.Distinct())
            {
                var listener = new TcpListener(IPAddress.Loopback,port);
                try
                {
                    listener.ExclusiveAddressUse = true;
                    listener.Start();
                    return port;
                }
                catch (SocketException) { }
                finally { listener.Stop(); }
            }
            return FreePort();
        }

        static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }

        public static ProcessStartInfo Command(string action)
        {
            return new ProcessStartInfo(Exe, action + " -c stdin") {
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
        }

        public static void Send(Process p, string config)
        {
            byte[] raw = Encoding.UTF8.GetBytes(config);
            using (var stream = p.StandardInput.BaseStream) stream.Write(raw, 0, raw.Length);
        }

        public static void Validate(Settings settings)
        {
            Check(Config.Build(settings, 19091, "offline-check", false), "订阅中含有内核不支持的参数，请尝试其他订阅格式。原订阅已保留。");
        }

        public static void ValidateRules(Settings settings)
        {
            var rules = Config.DirectRules(settings.Domains);
            var sets = new JArray();
            Config.AddDirectApps(rules,settings);
            Config.AddDomestic(rules,sets,settings.DomesticDirect);
            var json = JsonConvert.SerializeObject(new {
                outbounds = new[] { new { type = "direct", tag = "direct" } },
                route = new { rules, rule_set = sets }
            });
            Check(json, "直连规则校验失败，请检查正则表达式和离线规则库。原规则已保留。");
        }

        static void Check(string json, string error)
        {
            using (var p = Process.Start(Command("check")))
            {
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                Send(p, json);
                if (!p.WaitForExit(15000))
                {
                    p.Kill();
                    throw new InvalidOperationException("内核校验超时。");
                }
                if (p.ExitCode != 0) throw new InvalidOperationException(error);
            }
        }

        public async Task Start(Settings s, bool testing, string approvedProxy = null)
        {
            if (child != null) throw new InvalidOperationException("内核已启动。");
            if (!testing && s.SystemProxy && !s.Tun && SystemProxy.Pending)
                throw new InvalidOperationException("请重新打开轻舟，先处理上次的代理恢复记录。");
            if (!testing && (s.Tun || s.SystemProxy)) SystemProxy.VerifyTarget(SystemProxy.Current(),s.Tun ? null : approvedProxy);
            if (!testing && s.Tun && !new System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("虚拟网卡需要管理员权限。请在获准的设备上以管理员身份重新打开轻舟。");
            await Importer.CompleteResolver(s.Current);
            usesNodeResolver = Importer.ResolverUri(s.Current.NodeResolver) != null;
            var secret = Guid.NewGuid().ToString("N");
            int port = FreePort();
            while (port == s.Port) port = FreePort();
            servers = s.Current.Nodes.Select(node => ((string)node["server"] ?? "").Trim()).ToArray();
            int local = FreePort();
            while (local == port || local == s.Port) local = FreePort();
            latency = new Latency(local);
            var config = Config.Build(s, port, secret, testing, latency);
            job = CreateJobObject(IntPtr.Zero, null);
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE keeps the child tied to this window.
            byte[] limits = new byte[144];
            BitConverter.GetBytes(0x2000).CopyTo(limits, 16);
            if (job == IntPtr.Zero || !SetInformationJobObject(job, 9, limits, limits.Length))
                throw new InvalidOperationException("无法创建内核进程组。");
            child = Process.Start(Command("run"));
            if (!AssignProcessToJobObject(job, child.Handle))
                throw new InvalidOperationException("无法管理内核进程。Windows " + Marshal.GetLastWin32Error());
            child.BeginErrorReadLine();
            child.BeginOutputReadLine();
            await Task.Run(() => Send(child, config));
            api = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, MaxConnectionsPerServer = ParallelTests + 2 }) {
                BaseAddress = new Uri("http://127.0.0.1:" + port + "/"), Timeout = TimeSpan.FromSeconds(8)
            };
            api.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
            for (int i = 0; i < 50 && Alive; i++)
            {
                try
                {
                    var answer = JObject.Parse(await api.GetStringAsync("proxies/chosen"));
                    if ((string)answer["now"] == "node" + s.Current.Selected && Alive)
                    {
                        if (!testing && s.SystemProxy && !s.Tun)
                        {
                            SystemProxy.Apply(s.Port,approvedProxy,ref ownsProxy);
                        }
                        if (!testing)
                        {
                            traffic = new CancellationTokenSource();
                            var token = traffic.Token;
                            TrafficReader = Task.Run(() => WatchTraffic(token));
                        }
                        return;
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            throw new InvalidOperationException("内核未能启动，请检查端口是否占用、订阅是否有效。");
        }

        async Task WatchTraffic(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using (var response = await api.GetAsync("traffic", HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                    using (token.Register(response.Dispose))
                    using (var reader = new StreamReader(await response.EnsureSuccessStatusCode().Content.ReadAsStreamAsync().ConfigureAwait(false)))
                    {
                        while (!token.IsCancellationRequested)
                        {
                            var line = await reader.ReadLineAsync().ConfigureAwait(false);
                            if (line == null) break;
                            var sample = JObject.Parse(line);
                            latest = new TrafficSample((long)sample["down"], (long)sample["up"]);
                        }
                    }
                }
                catch (Exception) { if (token.IsCancellationRequested) return; }
                latest = null;
                await Task.Delay(2000, token).ConfigureAwait(false);
            }
        }

        public async Task Change(int index, bool mode)
        {
            var data = mode ? JsonConvert.SerializeObject(new { mode = Config.Modes[index] }) : JsonConvert.SerializeObject(new { name = "node" + index });
            using (var req = new HttpRequestMessage(new HttpMethod(mode ? "PATCH" : "PUT"), mode ? "configs" : "proxies/chosen"))
            {
                req.Content = new StringContent(data, Encoding.UTF8, "application/json");
                using (var response = await api.SendAsync(req)) response.EnsureSuccessStatusCode();
            }
        }

        public const int ParallelTests = 32;
        internal const int QuickBudget = 8000, RetryBudget = 12000;
        public const int TimedOut = -1, Unavailable = -2, ApiError = -3, DnsFailure = -4;
        public async Task<Measurement> Delay(int index, CancellationToken token, bool retry = false)
        {
            int limit = retry ? RetryBudget : QuickBudget;
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                budget.CancelAfter(limit);
                var watch = Stopwatch.StartNew();
                try
                {
                    foreach (Uri target in Latency.Targets)
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        if (limit - watch.ElapsedMilliseconds < 500) break;
                        var result = await latency.Measure(index, target, budget.Token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (result != null) return result;
                    }
                    int remaining = limit - (int)watch.ElapsedMilliseconds;
                    int value = remaining < 500 ? TimedOut :
                        await Probe(api,index,Latency.Targets[0].AbsoluteUri,budget.Token,remaining).ConfigureAwait(false);
                    if (!usesNodeResolver && value == Unavailable && await LookupFailed(servers[index],budget.Token).ConfigureAwait(false))
                        return new Measurement(DnsFailure);
                    return new Measurement(value);
                }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    return new Measurement(TimedOut);
                }
            }
        }

        static async Task<bool> LookupFailed(string host, CancellationToken token)
        {
            IPAddress ip;
            if (IPAddress.TryParse(host,out ip)) return false;
            try
            {
                var lookup = Dns.GetHostAddressesAsync(host);
                if (await Task.WhenAny(lookup,Task.Delay(3500,token)) != lookup) return false;
                return (await lookup).Length == 0;
            }
            catch (SocketException e)
            {
                return e.SocketErrorCode == SocketError.HostNotFound || e.SocketErrorCode == SocketError.NoData;
            }
            catch (ArgumentException) { return true; }
        }

        internal static async Task<int> Probe(HttpClient api, int index, string target, CancellationToken token, int timeout = QuickBudget)
        {
            try
            {
                using (var result = await api.GetAsync("proxies/node" + index + "/delay?timeout=" + timeout + "&url=" + Uri.EscapeDataString(target), token).ConfigureAwait(false))
                {
                    if ((int)result.StatusCode == 504 || (int)result.StatusCode == 408) return TimedOut;
                    if ((int)result.StatusCode == 503 || (int)result.StatusCode == 502) return Unavailable;
                    if (!result.IsSuccessStatusCode) return ApiError;
                    int delay;
                    var payload = JObject.Parse(await result.Content.ReadAsStringAsync());
                    return int.TryParse((string)payload["delay"], out delay) && delay >= 0 ? delay : ApiError;
                }
            }
            catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); return TimedOut; }
            catch (HttpRequestException) { return ApiError; }
            catch (JsonException) { return ApiError; }
        }

        public void Dispose()
        {
            try { if (ownsProxy) SystemProxy.Restore(); }
            finally
            {
                ownsProxy = false;
                if (traffic != null) { traffic.Cancel(); traffic.Dispose(); traffic = null; }
                if (api != null) api.Dispose();
                if (job != IntPtr.Zero) CloseHandle(job);
                job = IntPtr.Zero;
                if (child != null)
                {
                    using (child)
                    {
                        if (!child.WaitForExit(3000) && !child.HasExited)
                        {
                            try { child.Kill(); }
                            catch (System.ComponentModel.Win32Exception) { if (!child.HasExited) throw; }
                        }
                    }
                    child = null;
                }
            }
        }
    }
}
