using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace Luma
{
    public class Profile
    {
        public string Name, Url, Updated, NodeResolver;
        public SubscriptionUsage Usage;
        public int Selected, Skipped;
        public List<JObject> Nodes = new List<JObject>();
        [JsonIgnore] public JObject Current { get { return Nodes[Selected]; } }
        [JsonIgnore] public bool IsSingle { get { return Importer.IsSocksLink(Url); } }

        internal void RestoreUsage()
        {
            if (IsSingle || Usage != null) return;
            Usage = new SubscriptionUsage();
            var current = Current;
            var actual = Nodes.Where(n => !Usage.ReadLabel((string)n["tag"] ?? "")).ToList();
            if (actual.Count == 0 || actual.Count == Nodes.Count) return;
            Nodes = actual;
            Selected = Math.Max(0, Nodes.IndexOf(current));
        }
    }

    public sealed class SubscriptionUsage
    {
        public long? Upload, Download, Total, Expire, RemainingHint;
        public bool Permanent;
        public long CheckedAt;
        const long MaxSeconds = 253402300799;
        static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };
        static readonly Regex Traffic = new Regex(@"^\s*剩余流量\s*[:：]\s*([\d.]+)\s*([KMGT]?)(?:i?B)\s*$", RegexOptions.IgnoreCase);
        static readonly Regex Expiry = new Regex(@"^\s*(?:套餐到期|到期时间|有效期至)\s*[:：]\s*(长期有效|永久有效|永久|不限时|\d{4}[-/]\d{1,2}[-/]\d{1,2}(?: \d\d:\d\d(?::\d\d)?)?)\s*$");

        [JsonIgnore] public long? Remaining
        {
            get
            {
                if (!Total.HasValue || Total == 0 || !Upload.HasValue || !Download.HasValue) return RemainingHint;
                return Math.Max(0,Math.Max(0,Total.Value - Upload.Value) - Download.Value);
            }
        }

        public static string Size(long? bytes, bool compact = false)
        {
            if (!bytes.HasValue) return "未提供";
            double amount = bytes.Value;
            int i = 0;
            while (amount >= 1024 && i < Units.Length - 1) { amount /= 1024; i++; }
            string format = compact && amount >= 100 ? "0" : "0.##";
            return amount.ToString(format,CultureInfo.InvariantCulture) + " " + Units[i];
        }

        public string TimeLeft(DateTimeOffset now)
        {
            if (!Expire.HasValue || Expire <= 0 || Expire > MaxSeconds) return Permanent ? "长期有效" : "未提供";
            var left = DateTimeOffset.FromUnixTimeSeconds(Expire.Value) - now;
            if (left.TotalSeconds <= 0) return "已到期";
            if (left.TotalDays >= 1) return "还剩 " + (int)left.TotalDays + " 天";
            if (left.TotalHours >= 1) return "还剩 " + (int)left.TotalHours + " 小时";
            return left.TotalMinutes >= 1 ? "还剩 " + (int)left.TotalMinutes + " 分钟" : "不足 1 分钟";
        }

        public string LocalExpiry()
        {
            return Expire > 0 && Expire <= MaxSeconds ?
                DateTimeOffset.FromUnixTimeSeconds(Expire.Value).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
        }

        public bool ReadLabel(string tag)
        {
            var match = Traffic.Match(tag);
            double number;
            if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number))
            {
                int unit = Array.IndexOf(Units,match.Groups[2].Value.ToUpperInvariant() + "B");
                double bytes = number * Math.Pow(1024,unit);
                if (bytes >= long.MaxValue) return false;
                RemainingHint = (long)bytes;
                return true;
            }
            match = Expiry.Match(tag);
            if (!match.Success) return false;
            var value = match.Groups[1].Value;
            if (!char.IsDigit(value[0])) { Permanent = true; return true; }
            DateTimeOffset date;
            if (!DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out date)) return false;
            Expire = date.ToUnixTimeSeconds();
            return true;
        }

        public void ReadHeader(string header)
        {
            foreach (string field in header.Split(';',','))
            {
                string[] parts = field.Split('=');
                long n;
                if (parts.Length != 2 || !long.TryParse(parts[1].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out n)) continue;
                switch (parts[0].Trim().ToLowerInvariant())
                {
                    case "upload": Upload = n; break;
                    case "download": Download = n; break;
                    case "total": Total = n; break;
                    case "expire":
                        if (n >= 1000000000000 && n < 10000000000000) n /= 1000;
                        if (n > 0 && n <= MaxSeconds) { Expire = n; Permanent = false; }
                        break;
                }
            }
        }
    }

    public class Settings
    {
        public int Port = 17890, Active, Mode;
        public bool SystemProxy = true;
        public bool DomesticDirect = true, DingTalkDirect = true;
        public string[] DirectApps = new string[0];
        [JsonIgnore] public bool Tun;
        public string[] Domains = new string[0];
        public List<Profile> Profiles = new List<Profile>();
        [JsonIgnore] public Profile Current { get { return Profiles.ElementAtOrDefault(Active); } }

        internal static string[] ParseApps(string input)
        {
            var entries = input.Split('\r','\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
            foreach (var app in entries)
            {
                if (app.Length <= 4 || app.Length > 255 || !app.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ||
                    app.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new FormatException("每行填写一个程序名，例如 Example.exe，请勿填写路径或通配符。");
            }
            return entries.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public static string[] ParseDomains(string input)
        {
            var domains = new List<string>();
            foreach (var row in input.Split('\n','\r'))
            {
                var line = row.Trim();
                if (line.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
                {
                    var expression = line.Substring(6).Trim();
                    if (expression.Length == 0) throw new FormatException("regex: 后需要填写正则表达式。");
                    domains.Add("regex:" + expression);
                    continue;
                }
                foreach (var raw in Regex.Split(line, @"[\s,，;；]+").Where(x => x.Length > 0))
                {
                    string d = raw.TrimEnd('.').ToLowerInvariant();
                    if (d.StartsWith("*.") && d.LastIndexOf('*') == 0) d = d.Substring(2);
                    if (d.Contains("*"))
                    {
                        if (!Regex.IsMatch(d, @"^[a-z0-9.*-]+$") || !Regex.IsMatch(d, "[a-z0-9]"))
                            throw new FormatException("通配符规则请使用英文域名，例如 *metax*。");
                        domains.Add(Regex.Replace(d, @"\*+", "*"));
                        continue;
                    }
                    if (d.Length > 0) d = new IdnMapping().GetAscii(d);
                    if (d.Length > 253 || d.Split('.').Any(x => !Regex.IsMatch(x, @"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")))
                        throw new FormatException("请输入域名、通配符或 regex: 正则表达式。");
                    domains.Add(d);
                }
            }
            return domains.Distinct().ToArray();
        }
    }

    static class Store
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string source, string destination, int flags);

        internal static string Folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data");
        static string FileName { get { return Path.Combine(Folder, "profiles.json"); } }
        public static bool Exists { get { return File.Exists(FileName); } }

        static Settings Parse(string json)
        {
            var settings = JsonConvert.DeserializeObject<Settings>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None, MaxDepth = 64 });
            if (settings == null || settings.Profiles == null || settings.Domains == null || settings.DirectApps == null ||
                settings.Mode < 0 || settings.Mode > 2 || settings.Port < 1 || settings.Port > 65535 ||
                settings.Active < 0 || settings.Active >= Math.Max(1,settings.Profiles.Count) ||
                settings.Profiles.Any(p => p == null || p.Nodes == null || p.Selected < 0 || p.Selected >= p.Nodes.Count))
                throw new InvalidDataException();
            foreach (var p in settings.Profiles) p.RestoreUsage();
            return settings;
        }

        public static Settings Load()
        {
            return Exists ? Parse(File.ReadAllText(FileName, Encoding.UTF8)) : new Settings();
        }

        public static void Save(Settings value)
        {
            Directory.CreateDirectory(Folder);
            string temp = FileName + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(value), new UTF8Encoding(false));
            const int replaceExisting = 1, writeThrough = 8;
            if (!MoveFileEx(temp,FileName,replaceExisting | writeThrough))
                throw new IOException("无法保存配置。",new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        }
    }

    static class Importer
    {
        const int Limit = 4 * 1024 * 1024;

        public static async Task<Profile> Fetch(string name, string link)
        {
            link = link.Trim();
            if (IsSocksLink(link))
            {
                try
                {
                    var node = SocksNode(link);
                    if (!string.IsNullOrWhiteSpace(name)) node["tag"] = name.Trim();
                    return new Profile {
                        Name = (string)node["tag"], Url = link, NodeResolver = "",
                        Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Nodes = { node }
                    };
                }
                catch (FormatException)
                {
                    throw new FormatException("SOCKS5 链接无效，请检查账号、密码、服务器和端口。");
                }
            }
            var profile = await Download(name, link, NativeAgent).ConfigureAwait(false);
            await CompleteResolver(profile).ConfigureAwait(false);
            return profile;
        }
        const string NativeAgent = "sing-box/1.14.9 Luma/3.1";

        public static async Task<SubscriptionUsage> FetchUsage(string link)
        {
            if (IsSocksLink(link)) return null;
            var result = await Download("",link,NativeAgent).ConfigureAwait(false);
            return result.Usage;
        }

        internal static Uri ResolverUri(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != "https" ||
                uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port != 443 ||
                !uri.Host.Contains(".") || uri.Host.EndsWith(".local",StringComparison.OrdinalIgnoreCase))
                return null;
            return uri;
        }

        internal static string MatchResolver(Profile profile, Profile alternate)
        {
            if (ResolverUri(alternate.NodeResolver) == null) return "";
            var endpoints = new HashSet<string>(alternate.Nodes.Select(Endpoint), StringComparer.OrdinalIgnoreCase);
            return profile.Nodes.All(n => endpoints.Contains(Endpoint(n))) ? alternate.NodeResolver : "";
        }

        static string Endpoint(JObject n)
        {
            return (string)n["server"] + ":" + (int)n["server_port"];
        }

        public static async Task CompleteResolver(Profile profile)
        {
            if (profile.IsSingle || profile.NodeResolver != null || string.IsNullOrEmpty(profile.Url)) return;
            if (profile.Nodes.All(n => Uri.CheckHostName((string)n["server"]) != UriHostNameType.Dns))
            {
                profile.NodeResolver = "";
                return;
            }
            try
            {
                var alternate = await Download(profile.Name, profile.Url, "Luma/3.1 (Clash.Meta)").ConfigureAwait(false);
                profile.NodeResolver = MatchResolver(profile, alternate);
            }
            catch (FormatException) { }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
        }

        static async Task<Profile> Download(string name, string link, string agent)
        {
            Uri uri;
            if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out uri) || uri.Scheme != "https" || uri.UserInfo != "")
                throw new FormatException("请输入 HTTPS 订阅地址或 socks://、socks5:// 节点链接。");
            using (var client = new HttpClient(new HttpClientHandler {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = false
            }))
            {
                client.Timeout = TimeSpan.FromSeconds(agent.StartsWith("Luma/") ? 10 : 25);
                client.MaxResponseContentBufferSize = Limit;
                client.DefaultRequestHeaders.UserAgent.ParseAdd(agent);
                Uri current = uri;
                for (int hop = 0; hop < 5; hop++)
                using (var response = await client.GetAsync(current).ConfigureAwait(false))
                {
                    if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400 && response.Headers.Location != null)
                    {
                        current = new Uri(current, response.Headers.Location);
                        if (current.Scheme != "https" || current.UserInfo != "") break;
                        continue;
                    }
                    if (!response.IsSuccessStatusCode)
                        throw new FormatException("订阅服务器返回 HTTP " + (int)response.StatusCode + "，请检查链接是否过期。");
                    var p = Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    IEnumerable<string> headers;
                    if (response.Headers.TryGetValues("Subscription-Userinfo",out headers))
                        foreach (string value in headers) p.Usage.ReadHeader(value);
                    p.Usage.CheckedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    p.Name = name.Trim().Length == 0 ? uri.Host : name.Trim();
                    p.Url = link.Trim();
                    p.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                    return p;
                }
            }
            throw new FormatException("订阅重定向异常，请使用最终的 HTTPS 地址。");
        }

        static string Decode(string value)
        {
            string s = Regex.Replace(value, @"\s", "").Replace('-', '+').Replace('_', '/');
            return Encoding.UTF8.GetString(Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '=')));
        }

        static string S(JToken src, string field, string fallback = "")
        {
            return src == null || src[field] == null ? fallback : src[field].ToString();
        }

        static bool Yes(string value)
        {
            return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        static JObject Filter(JObject src, string keys)
        {
            var result = new JObject();
            if (src != null)
                foreach (string k in keys.Split(' '))
                    if (src[k] != null) result[k] = src[k].DeepClone();
            return result;
        }

        static JObject Native(JObject src)
        {
            var node = Filter(src, "tag type server server_port password username uuid method security alter_id flow version udp_over_tcp up_mbps down_mbps congestion_control udp_relay_mode network packet_encoding obfs");
            if (src["detour"] != null || src["plugin"] != null) throw new FormatException();
            if (src["tls"] != null)
            {
                var tls = Filter((JObject)src["tls"], "enabled server_name insecure alpn utls reality disable_sni min_version max_version");
                node["tls"] = tls;
            }
            if (src["transport"] != null)
                node["transport"] = Filter((JObject)src["transport"], "type host path headers service_name method max_early_data early_data_header_name");
            return node;
        }

        static JObject ConvertProxy(JObject x)
        {
            string type = S(x, "type").ToLowerInvariant();
            if (type == "ss") type = "shadowsocks";
            if (type == "socks5") type = "socks";
            if (type == "hy2") type = "hysteria2";
            var n = Filter(x, "server password username uuid flow");
            n["type"] = type;
            n["server_port"] = int.Parse(S(x, "port"));
            n["tag"] = S(x, "name");
            if (x["plugin"] != null) throw new FormatException();
            if (type == "shadowsocks") n["method"] = S(x, "cipher");
            if (type == "vmess")
            {
                n["security"] = S(x, "cipher", "auto");
                n["alter_id"] = int.Parse(S(x, "alterId", "0"));
            }
            if (type == "hysteria2" && x["obfs"] != null)
                n["obfs"] = JObject.FromObject(new { type = S(x,"obfs"), password = S(x,"obfs-password") });
            var reality = x["reality-opts"];
            if (Yes(S(x, "tls")) || type == "trojan" || type == "anytls" || type == "hysteria2" || type == "tuic" || reality != null)
            {
                var tls = new JObject();
                tls["enabled"] = true;
                tls["server_name"] = S(x, "servername", S(x, "sni", S(x,"server")));
                if (Yes(S(x, "skip-cert-verify"))) tls["insecure"] = true;
                if (x["alpn"] != null) tls["alpn"] = x["alpn"];
                if (reality != null || x["client-fingerprint"] != null)
                    tls["utls"] = JObject.FromObject(new { enabled = true, fingerprint = S(x, "client-fingerprint","chrome") });
                if (reality != null)
                    tls["reality"] = JObject.FromObject(new { enabled = true, public_key = S(reality,"public-key"), short_id = S(reality,"short-id") });
                n["tls"] = tls;
            }
            string net = S(x, "network", "tcp");
            if (net == "ws")
            {
                var opt = x["ws-opts"];
                var ws = new JObject();
                ws["type"] = "ws";
                ws["path"] = S(opt, "path","/");
                if (opt != null && opt["headers"] != null) ws["headers"] = opt["headers"];
                n["transport"] = ws;
            }
            else if (net == "grpc")
                n["transport"] = JObject.FromObject(new { type = "grpc", service_name = S(x["grpc-opts"],"grpc-service-name") });
            else if (net != "tcp" && net != "") throw new FormatException();
            return n;
        }

        internal static bool IsSocksLink(string link)
        {
            return link != null && (link.StartsWith("socks://", StringComparison.OrdinalIgnoreCase) ||
                link.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase));
        }

        static JObject SocksNode(string link)
        {
            var parts = link.Substring(link.IndexOf(':') + 3).Split(new[] { '#' }, 2);
            string authority = parts[0];
            if (authority.Any(char.IsWhiteSpace) || authority.Contains("?")) throw new FormatException();
            // Standard Base64 can contain slashes, so separate credentials before URI parsing.
            int at = authority.LastIndexOf('@');
            string endpoint = authority.Substring(at + 1);
            if (endpoint.EndsWith("/")) endpoint = endpoint.Substring(0, endpoint.Length - 1);
            Uri uri;
            if (endpoint.IndexOfAny(new[] { '/', '\\' }) >= 0 ||
                !Uri.TryCreate("socks://" + endpoint, UriKind.Absolute, out uri) ||
                uri.Port < 1 || uri.HostNameType == UriHostNameType.Basic || uri.Host.Length == 0)
                throw new FormatException();
            string label = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]).Trim() : "";
            var node = JObject.FromObject(new {
                type = "socks", version = "5", server = uri.Host.Trim('[',']'), server_port = uri.Port,
                tag = label.Length > 0 ? label : endpoint
            });
            if (at >= 0)
            {
                string auth = authority.Substring(0, at);
                int split = auth.IndexOf(':');
                string user, password;
                if (split >= 0)
                {
                    user = Uri.UnescapeDataString(auth.Substring(0, split));
                    password = Uri.UnescapeDataString(auth.Substring(split + 1));
                }
                else
                {
                    auth = Uri.UnescapeDataString(auth);
                    if (!auth.Contains(":")) auth = Decode(auth);
                    split = auth.IndexOf(':');
                    if (split < 1) throw new FormatException();
                    user = auth.Substring(0, split);
                    password = auth.Substring(split + 1);
                }
                if (user.Length == 0 || password.Length == 0 || Encoding.UTF8.GetByteCount(user) > 255 ||
                    Encoding.UTF8.GetByteCount(password) > 255) throw new FormatException();
                node["username"] = user;
                node["password"] = password;
            }
            return node;
        }

        static JObject Share(string line)
        {
            if (IsSocksLink(line)) return SocksNode(line);
            if (line.StartsWith("vmess://"))
            {
                var v = JObject.Parse(Decode(line.Substring(8).Split('#')[0]));
                return ConvertProxy(JObject.FromObject(new {
                    type = "vmess", name = S(v,"ps"), server = S(v,"add"), port = S(v,"port"), uuid = S(v,"id"),
                    alterId = S(v,"aid","0"), network = S(v,"net"), tls = S(v,"tls") == "tls",
                    sni = S(v,"sni",S(v,"host")), ws_opts = new { path = S(v,"path"), headers = new { Host = S(v,"host") } },
                    grpc_opts = new { service_name = S(v,"path") }
                }).WithOptions());
            }
            if (line.StartsWith("ss://") && !line.Split('#')[0].Contains("@"))
            {
                string[] parts = line.Substring(5).Split('#');
                string full = Decode(parts[0]);
                int at = full.LastIndexOf('@');
                line = "ss://" + Uri.EscapeDataString(full.Substring(0,at)) + full.Substring(at) + (parts.Length > 1 ? "#" + parts[1] : "");
            }
            var uri = new Uri(line);
            var q = HttpUtility.ParseQueryString(uri.Query);
            string user = Uri.UnescapeDataString(uri.UserInfo);
            var x = JObject.FromObject(new { type = uri.Scheme, server = uri.Host.Trim('[',']'), port = uri.Port,
                name = Uri.UnescapeDataString(uri.Fragment.TrimStart('#')), sni = q["sni"] ?? uri.Host,
                network = q["type"] ?? "tcp", tls = q["security"] == "tls",
                ws_opts = new { path = q["path"] ?? "/", headers = new { Host = q["host"] ?? uri.Host } },
                grpc_opts = new { service_name = q["serviceName"] ?? "" }
            }).WithOptions();
            if (q["plugin"] != null || q["obfs"] != null) throw new FormatException();
            if (uri.Scheme == "ss")
            {
                if (!user.Contains(":")) user = Decode(user);
                x["cipher"] = user.Substring(0,user.IndexOf(':'));
                x["password"] = user.Substring(user.IndexOf(':') + 1);
            }
            else if (uri.Scheme == "vless")
            {
                x["uuid"] = user;
                if (!string.IsNullOrEmpty(q["flow"])) x["flow"] = q["flow"];
                if (q["security"] == "reality")
                {
                    var r = new JObject();
                    r["public-key"] = q["pbk"];
                    r["short-id"] = q["sid"] ?? "";
                    x["reality-opts"] = r;
                }
            }
            else if (new[] {"trojan","hysteria2","hy2"}.Contains(uri.Scheme)) x["password"] = user;
            else throw new FormatException();
            if (q["fp"] != null) x["client-fingerprint"] = q["fp"];
            if (q["alpn"] != null) x["alpn"] = new JArray(q["alpn"].Split(','));
            return ConvertProxy(x);
        }

        static JObject WithOptions(this JObject obj)
        {
            foreach (var key in new[] { "ws","grpc" })
            {
                obj[key + "-opts"] = obj[key + "_opts"];
                obj.Remove(key + "_opts");
            }
            obj["grpc-opts"]["grpc-service-name"] = obj["grpc-opts"]["service_name"];
            return obj;
        }

        static JArray ReadYaml(string raw, Profile profile)
        {
            var parser = new Parser(new StringReader(raw));
            int depth = 0;
            while (parser.MoveNext())
            {
                if (parser.Current is AnchorAlias || (depth += parser.Current.NestingIncrease) > 48)
                    throw new FormatException();
            }
            var data = new DeserializerBuilder().Build().Deserialize<Dictionary<string,object>>(raw);
            if (data.ContainsKey("dns") && data["dns"] != null)
                profile.NodeResolver = ReadResolver(JToken.FromObject(data["dns"]));
            else profile.NodeResolver = "";
            return JArray.FromObject(data["proxies"]);
        }

        static string ReadResolver(JToken dns)
        {
            var entries = dns is JObject ? dns["proxy-server-nameserver"] as JArray : null;
            if (entries == null) return "";
            foreach (var entry in entries)
            {
                if (entry.Type != JTokenType.String) continue;
                var uri = ResolverUri((string)entry);
                if (uri != null) return uri.AbsoluteUri;
            }
            return "";
        }

        public static Profile Parse(string raw)
        {
            var result = new Profile { Usage = new SubscriptionUsage() };
            JArray items;
            bool yaml = false, links = false;
            try
            {
                raw = raw.Trim().TrimStart('\uFEFF').Trim();
                if (Regex.IsMatch(raw, @"^[A-Za-z0-9+/_=\s-]+$")) raw = Decode(raw).Trim();
                if (raw.StartsWith("{") || raw.StartsWith("["))
                {
                    var json = JsonConvert.DeserializeObject<JToken>(raw, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None, MaxDepth = 48 });
                    var obj = json as JObject;
                    yaml = obj != null && obj["proxies"] != null;
                    if (yaml) result.NodeResolver = ReadResolver(obj["dns"]);
                    items = obj == null ? (JArray)json : (JArray)(obj[yaml ? "proxies" : "outbounds"] ?? new JArray(obj));
                }
                else if (Regex.IsMatch(raw, @"(?m)^proxies\s*:"))
                {
                    yaml = true;
                    items = ReadYaml(raw, result);
                }
                else
                {
                    result.NodeResolver = "";
                    links = true;
                    items = new JArray(Regex.Split(raw, @"\s+").Where(s => s.Contains("://")));
                }
            }
            catch { throw new FormatException("订阅解析失败，请检查 JSON、YAML 或节点链接格式。"); }
            foreach (var item in items)
            {
                try
                {
                    if (!links && result.Usage.ReadLabel(S(item,yaml ? "name" : "tag"))) continue;
                    var n = links ? Share(item.ToString()) : yaml ? ConvertProxy((JObject)item) : Native((JObject)item);
                    string type = S(n,"type");
                    if (new[] { "direct","block","dns","selector","urltest" }.Contains(type)) continue;
                    if (!new[] {"shadowsocks","trojan","vmess","vless","hysteria2","tuic","socks","http","anytls"}.Contains(type))
                        throw new FormatException();
                    int port = int.Parse(S(n,"server_port"));
                    if (port < 1 || port > 65535 || string.IsNullOrWhiteSpace(S(n,"server"))) throw new FormatException();
                    n["server_port"] = port;
                    if (string.IsNullOrWhiteSpace(S(n,"tag"))) n["tag"] = S(n,"server");
                    if (links && result.Usage.ReadLabel(S(n,"tag"))) continue;
                    result.Nodes.Add(n);
                }
                catch { result.Skipped++; }
            }
            if (result.Nodes.Count == 0) throw new FormatException("没有可用节点，请确认订阅提供 sing-box、Clash proxies 或常见分享链接。");
            return result;
        }
    }
}
