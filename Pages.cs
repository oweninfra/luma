using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Luma
{
    sealed partial class App
    {
        bool refreshingUsage;

        static string Balance(SubscriptionUsage usage)
        {
            return usage.Remaining.HasValue ? "剩余 " + SubscriptionUsage.Size(usage.Remaining) : "流量未提供";
        }

        void DrawPlan()
        {
            var text = Get<TextBlock>("Plan");
            var usage = s.Current == null ? null : s.Current.Usage;
            if (usage == null || (!usage.Remaining.HasValue && !usage.Expire.HasValue && !usage.Permanent))
            {
                text.Visibility = Visibility.Collapsed;
                return;
            }
            string left = usage.TimeLeft(DateTimeOffset.Now);
            text.Text = Balance(usage) + "   ·   " + (left == "未提供" ? "到期时间未提供" : left);
            text.ToolTip = text.Text + "   " + usage.LocalExpiry();
            text.Visibility = Visibility.Visible;
        }

        static void UsageRow(StackPanel box, SubscriptionUsage usage)
        {
            var row = new DockPanel();
            string expiry = usage.TimeLeft(DateTimeOffset.Now);
            var date = usage.LocalExpiry();
            var remaining = usage.Remaining;
            var total = usage.Total;
            var expiring = usage.Expire > 0 && usage.Expire < DateTimeOffset.Now.AddDays(7).ToUnixTimeSeconds();
            Right(row, Label(expiry == "未提供" ? "到期时间未提供" : expiry + (date == "" ? "" : "   ·   " + date), 13, expiring ? "#AB4829" : Muted));
            var left = Label(Balance(usage) + (total > 0 ? "  /  " + SubscriptionUsage.Size(total) : ""), 15, remaining.HasValue ? Accent : Muted, true);
            left.ToolTip = "上传 " + SubscriptionUsage.Size(usage.Upload) + "    下载 " + SubscriptionUsage.Size(usage.Download);
            row.Children.Add(left);
            Put(box,row,12);
            if (total > 0 && remaining.HasValue)
            {
                double fraction = Math.Min(1,(double)remaining.Value/total.Value);
                var track = new Grid { Height = 5, Background = Color("#ECF1F4") };
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fraction,GridUnitType.Star) });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1-fraction,GridUnitType.Star) });
                track.Children.Add(new Border { Background = Color(fraction < .1 ? "#CE713A" : "#0E897D"), CornerRadius = new CornerRadius(3) });
                track.ToolTip = "剩余 " + fraction.ToString("P1");
                Put(box,track,9);
            }
        }

        async Task RefreshUsage(bool manual)
        {
            if (refreshingUsage) return;
            long cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1800;
            var targets = s.Profiles.Where(p => !p.IsSingle && (manual || p.Usage == null || p.Usage.CheckedAt < cutoff)).ToArray();
            if (targets.Length == 0) return;
            refreshingUsage = true;
            var refresh = Get<Button>("RefreshUsage");
            refresh.Content = "刷新中…";
            refresh.IsEnabled = false;
            int changed = 0;
            try
            {
                using (var slots = new SemaphoreSlim(3))
                {
                    await Task.WhenAll(targets.Select(async p => {
                        await slots.WaitAsync();
                        try
                        {
                            var usage = await Importer.FetchUsage(p.Url);
                            if (!s.Profiles.Contains(p)) return;
                            p.Usage = usage;
                            changed++;
                        }
                        catch (Exception) { return; }
                        finally { slots.Release(); }
                    }));
                }
                if (changed > 0) Store.Save(s);
                if (tab == 0) DrawPlan();
                if (tab == 1)
                {
                    page.Children.Clear();
                    DrawProfiles();
                    if (changed != targets.Length) Say("部分用量刷新失败，保留上次数据。",true);
                    else if (manual) Say("已刷新 " + changed + " 份订阅的用量。");
                }
            }
            catch (Exception) { if (tab == 1) Say("保存用量失败，请检查程序目录是否可写。",true); }
            finally
            {
                refreshingUsage = false;
                refresh.Content = "刷新用量";
                refresh.IsEnabled = true;
            }
        }

        static Button ActionButton(string name, Action action)
        {
            var b = Btn(name, action, Accent, "White");
            b.HorizontalAlignment = HorizontalAlignment.Left;
            return b;
        }

        void ResetNodes()
        {
            delays.Clear();
            measurements.Clear();
            sorted = false;
            search.Clear();
        }

        void DrawProfiles()
        {
            if (s.Profiles.Count == 0)
            {
                var card = Card(page, "添加订阅或节点", "支持 HTTPS 订阅和单个 SOCKS5 节点。");
                Put(card, ActionButton("导入链接", () => Navigate(4)), 18);
            }
            for (int i = 0; i < s.Profiles.Count; i++)
            {
                int index = i;
                var p = s.Profiles[i];
                string info = p.IsSingle ? "SOCKS5   ·   单节点" : p.Nodes.Count + " 个节点   ·   " + p.Updated + " 更新";
                if (!string.IsNullOrEmpty(p.NodeResolver)) info += "   ·   节点专用 DNS";
                if (p.Skipped != 0) info += "   ·   跳过 " + p.Skipped + " 项";
                var box = Card(page, (index == s.Active ? "✓   " : "") + p.Name, info);
                var usage = p.Usage ?? new SubscriptionUsage();
                if (!p.IsSingle) UsageRow(box,usage);
                var row = new DockPanel();
                Right(row, Btn("删除", () => Run(() => Remove(index)), "#FDF0ED", "#A04131"));
                Right(row, Btn("编辑", () => Navigate(4, index), "#F3F8F7"));
                if (!p.IsSingle) Right(row, Btn("更新", () => Run(() => Import(p.Name, p.Url, index)), "#F3F8F7"));
                if (usage.CheckedAt > 0)
                    Right(row, Label("用量 " + DateTimeOffset.FromUnixTimeSeconds(usage.CheckedAt).ToLocalTime().ToString("MM-dd HH:mm"), 12, Muted));
                row.Children.Add(ActionButton(index == s.Active ? "查看节点" : p.IsSingle ? "使用节点" : "使用订阅", () => Run(async () => {
                    if (s.Active != index)
                    {
                        if (!Stopped()) return;
                        int old = s.Active;
                        s.Active = index;
                        try { Store.Save(s); } catch { s.Active = old; throw; }
                        ResetNodes();
                    }
                    Navigate(0);
                    await Task.CompletedTask;
                })));
                Put(box, row, 18);
            }
        }

        async Task Remove(int index)
        {
            if (!Stopped() || !Ask("确定删除「" + s.Profiles[index].Name + "」？")) return;
            var old = s.Profiles[index];
            int active = s.Active;
            s.Profiles.RemoveAt(index);
            if (index <= s.Active) s.Active = Math.Max(0,s.Active - 1);
            try { Store.Save(s); }
            catch { s.Profiles.Insert(index,old); s.Active = active; throw; }
            ResetNodes();
            Navigate(1);
            await Task.CompletedTask;
        }

        void DrawEditor()
        {
            var old = editing >= 0 ? s.Profiles[editing] : null;
            var box = Card(page, "订阅或单节点", "支持 HTTPS 订阅，也可以直接粘贴 socks:// 或 socks5:// 链接。");
            Put(box, Label("名称（可选）"), 24);
            var name = new TextBox { Text = old == null ? "" : old.Name, MaxLength = 64 };
            Put(box, name, 8);
            Put(box, Label("订阅地址或节点链接"), 18);
            var link = new PasswordBox { Padding = new Thickness(10), FontSize = 14, Background = Color("#F3F8F7"),
                BorderThickness = new Thickness(0), Password = old == null ? "" : old.Url };
            Put(box, link, 8);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            bool keepCurrent = old == null && engine != null;
            actions.Children.Add(ActionButton(old != null ? "保存" : keepCurrent ? "添加" : "导入并使用", () => Run(() => Import(name.Text, link.Password, editing))));
            actions.Children.Add(Btn("取消", () => Navigate(1)));
            Put(box, actions, 24);
            if (keepCurrent) Put(box, Label("添加后继续使用当前节点，连接不会中断。", 13, Accent), 14);
            Put(box, Label("仅导入可信链接。链接和节点明文保存在 Data 文件夹，请勿分享个人数据。", 13, Muted), 22);
        }

        async Task Import(string name, string link, int index)
        {
            if (index >= 0 && !Stopped()) return;
            if (s.Profiles.Where((entry,i) => index != i && entry.Url == link.Trim()).Any())
                throw new FormatException("此链接已添加，请在订阅管理里编辑。");
            Say("正在导入并校验节点…");
            var p = await Task.Run(() => Importer.Fetch(name,link));
            var old = index < 0 ? null : s.Profiles[index];
            if (old != null)
                p.Selected = Math.Max(0,p.Nodes.FindIndex(n => (string)n["tag"] == (string)old.Current["tag"]));
            var candidate = new Settings { Port = s.Port, Domains = s.Domains, DirectApps = s.DirectApps,
                DomesticDirect = s.DomesticDirect, DingTalkDirect = s.DingTalkDirect };
            candidate.Profiles.Add(p);
            await Task.Run(() => Engine.Validate(candidate));
            if (p.Skipped > 0 && !Ask("可用节点 " + p.Nodes.Count + " 个，跳过 " + p.Skipped + " 项不支持的配置。继续保存吗？")) return;
            if (p.Nodes.Any(n => (bool?)n.SelectToken("tls.insecure") == true) &&
                !Ask("部分节点关闭了 TLS 证书校验，存在连接风险。确认信任这些节点吗？")) return;
            SaveProfile(p, index);
        }

        void SaveProfile(Profile p, int index)
        {
            int active = s.Active;
            var old = index < 0 ? null : s.Profiles[index];
            bool keepCurrent = old == null && engine != null;
            if (old == null)
            {
                s.Profiles.Add(p);
                if (!keepCurrent) s.Active = s.Profiles.Count - 1;
            }
            else s.Profiles[index] = p;
            try { Store.Save(s); }
            catch
            {
                if (old == null) s.Profiles.Remove(p);
                else s.Profiles[index] = old;
                s.Active = active;
                throw;
            }
            if (!keepCurrent) ResetNodes();
            Navigate(old == null && !keepCurrent ? 0 : 1);
            Say("已保存 " + p.Nodes.Count + " 个节点" + (p.Skipped > 0 ? "，跳过 " + p.Skipped + " 项" : "") +
                (keepCurrent ? "，当前连接保持不变。" : "。"));
        }

        CheckBox SettingSwitch(StackPanel box, string label, string hint, bool enabled)
        {
            var row = new DockPanel();
            var toggle = new CheckBox { IsChecked = enabled, Style = (Style)window.FindResource("DirectSwitch"), ToolTip = hint };
            System.Windows.Automation.AutomationProperties.SetName(toggle,label);
            Right(row,toggle);
            var caption = Label(label,14,Dark,true);
            caption.Margin = new Thickness(0,0,16,0);
            row.Children.Add(caption);
            row.Children.Add(Label(hint,13,Muted));
            Put(box,row,10);
            return toggle;
        }

        void DrawDomains()
        {
            var automatic = Card(page, "自动直连", "");
            var domestic = SettingSwitch(automatic, "国内直连", "规则模式下匹配国内域名和 IP", s.DomesticDirect);
            var ding = SettingSwitch(automatic, "钉钉直连", "钉钉和专属钉钉 · 规则与全局模式", s.DingTalkDirect);
            var box = Card(page, "自定义直连", "每行一条，规则和全局模式均生效。");
            var columns = new Grid();
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            var left = new StackPanel { Margin = new Thickness(0,0,9,0) };
            var right = new StackPanel { Margin = new Thickness(9,0,0,0) };
            Grid.SetColumn(right,1);
            columns.Children.Add(left);
            columns.Children.Add(right);
            Put(box,columns,12);
            var title = Label("排除域名",14,Dark,true);
            title.Height = 32;
            Put(left,title);
            var field = new TextBox { Text = string.Join(Environment.NewLine,s.Domains), Height = 126,
                AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
            Put(left,field,6);
            Put(left,Label("支持子域名、*关键词* 和 regex: 正则",12,Muted),8);
            var apps = new TextBox { Text = string.Join(Environment.NewLine,s.DirectApps), Height = 126,
                AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
            var header = new DockPanel { Height = 32 };
            var select = Btn("选择程序", () => {
                var picker = new Microsoft.Win32.OpenFileDialog { Filter = "应用程序 (*.exe)|*.exe", Multiselect = true };
                if (picker.ShowDialog(window) != true) return;
                var existing = apps.Text.Split('\r','\n').Select(line => line.Trim()).Where(line => line.Length > 0);
                apps.Text = string.Join(Environment.NewLine,existing.Concat(picker.SafeFileNames).Distinct(StringComparer.OrdinalIgnoreCase));
                apps.ScrollToEnd();
            },"#E6F7F3",Accent);
            select.MinHeight = 28;
            select.Padding = new Thickness(10,3,10,3);
            select.FontSize = 13;
            Right(header,select);
            header.Children.Add(Label("排除应用",14,Dark,true));
            Put(right,header);
            Put(right,apps,6);
            Put(right,Label("按程序名匹配，例如 Example.exe",12,Muted),8);
            Put(box, ActionButton("保存规则", () => Run(async () => {
                await Task.Yield();
                if (!Stopped()) return;
                var programs = Settings.ParseApps(apps.Text);
                string[] domains;
                try { domains = Settings.ParseDomains(field.Text); }
                catch (ArgumentException) { throw new FormatException("域名格式错误，请逐行检查。"); }
                var candidate = new Settings { Domains = domains, DirectApps = programs,
                    DomesticDirect = domestic.IsChecked == true, DingTalkDirect = ding.IsChecked == true };
                await Task.Run(() => Engine.ValidateRules(candidate));
                var old = s.Domains;
                var oldApps = s.DirectApps;
                bool oldDomestic = s.DomesticDirect, oldDing = s.DingTalkDirect;
                s.Domains = domains;
                s.DirectApps = programs;
                s.DomesticDirect = candidate.DomesticDirect;
                s.DingTalkDirect = candidate.DingTalkDirect;
                try { Store.Save(s); }
                catch
                {
                    s.Domains = old;
                    s.DirectApps = oldApps;
                    s.DomesticDirect = oldDomestic;
                    s.DingTalkDirect = oldDing;
                    throw;
                }
                Navigate(2);
                Say("已保存直连规则，下次连接生效。");
            })), 20);
        }

        void DrawSettings()
        {
            var start = Card(page, "启动与后台", "");
            var auto = SettingSwitch(start, "开机自启", "登录 Windows 后启动到系统托盘", false);
            try { auto.IsChecked = login.Enabled; }
            catch (Exception ex)
            {
                auto.IsEnabled = false;
                Say(ex is InvalidOperationException ? ex.Message : "无法读取 Windows 启动文件夹。",true);
            }
            auto.Click += delegate {
                bool requested = auto.IsChecked == true;
                try
                {
                    login.Set(requested);
                    Say(requested ? "已开启登录自启，代理仍需手动开启。" : "已关闭登录自启。");
                }
                catch (Exception ex)
                {
                    auto.IsChecked = !requested;
                    Say(ex is InvalidOperationException ? ex.Message : "无法更改启动项，请检查 Windows 启动文件夹权限。",true);
                }
            };
            Put(start,Label("最小化保留在任务栏，关闭窗口后收进托盘。右键托盘图标可退出轻舟。",13,Muted),12);
            var box = Card(page, "本地端口", "HTTP / SOCKS5   ·   127.0.0.1");
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var field = new TextBox { Text = s.Port.ToString(), Width = 130, MaxLength = 5, Margin = new Thickness(0,0,12,0) };
            row.Children.Add(field);
            row.Children.Add(ActionButton("保存端口", () => Run(async () => {
                await Task.Yield();
                if (!Stopped()) return;
                int port;
                if (!int.TryParse(field.Text, out port) || port < 1 || port > 65535)
                    throw new FormatException("请输入 1 到 65535 之间的端口号。");
                int old = s.Port;
                s.Port = port;
                try { Store.Save(s); } catch { s.Port = old; throw; }
                Say("本地代理端口已保存。");
            })));
            Put(box, row, 18);
            Card(page, "便携数据", "退出后复制整个目录即可迁移。Data 含明文凭据，请勿分享。");
            Put(page, Label("轻舟 3.1   ·   sing-box 1.14.9", 12, Muted), 18);
        }
    }
}
