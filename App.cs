using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using Newtonsoft.Json.Linq;

namespace Luma
{
    sealed partial class App
    {
        const string Accent = "#0E897D", Dark = "#183433", Muted = "#607574";
        static readonly string[] Pages = { "连接", "订阅管理", "直连规则", "设置" };
        static readonly string[] Symbols = { "\uE80F", "\uE8F1", "\uE72E", "\uE713" };
        static readonly string[] Modes = { "规则", "全局", "直连" };
        static readonly string[] Routes = { "系统代理", "虚拟网卡", "仅本地" };
        readonly Dictionary<int, int> delays = new Dictionary<int, int>();
        readonly Dictionary<int, Measurement> measurements = new Dictionary<int, Measurement>();
        readonly Dictionary<int, TextBlock> readings = new Dictionary<int, TextBlock>();
        readonly Dictionary<int, Border> markers = new Dictionary<int, Border>();
        readonly Dictionary<int, System.Windows.Shapes.Path> bars = new Dictionary<int, System.Windows.Shapes.Path>();
        readonly Dictionary<int, Button> tiles = new Dictionary<int, Button>();
        readonly Dictionary<int, TextBlock> titles = new Dictionary<int, TextBlock>();
        readonly DispatcherTimer monitor = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        readonly System.Diagnostics.Stopwatch uptime = new System.Diagnostics.Stopwatch();
        readonly Window window;
        System.Windows.Forms.NotifyIcon tray;
        System.Drawing.Icon idleIcon, activeIcon;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);

        static System.Drawing.Icon StatusIcon(bool running)
        {
            using (var bitmap = new System.Drawing.Bitmap(32,32))
            using (var canvas = System.Drawing.Graphics.FromImage(bitmap))
            using (var fill = new System.Drawing.SolidBrush(running ? System.Drawing.Color.FromArgb(14,137,125) : System.Drawing.Color.FromArgb(86,110,107)))
            {
                canvas.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                canvas.FillEllipse(fill,1,1,30,30);
                var white = System.Drawing.Brushes.White;
                canvas.FillPolygon(white,new[] { new System.Drawing.Point(6,19),new System.Drawing.Point(15,6),new System.Drawing.Point(15,19) });
                canvas.FillPolygon(white,new[] { new System.Drawing.Point(17,19),new System.Drawing.Point(17,9),new System.Drawing.Point(25,19) });
                canvas.FillPie(white,6,17,20,9,0,180);
                var handle = bitmap.GetHicon();
                try { return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone(); }
                finally { DestroyIcon(handle); }
            }
        }
        readonly LoginShortcut login = new LoginShortcut(Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Assembly.GetExecutingAssembly().Location);
        bool exiting;
        EventWaitHandle activate;

        void ExitFromTray()
        {
            if (exiting) return;
            exiting = true;
            window.Close();
        }

        void Reveal()
        {
            if (exiting) return;
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Show();
            window.Activate();
        }

        void HideToTray()
        {
            tray.Visible = true;
            if (window.IsVisible) window.Hide();
        }

        void SetupTray()
        {
            var menu = new System.Windows.Forms.ContextMenuStrip();
            var power = menu.Items.Add("开启代理");
            power.Click += delegate {
                if (busy) return;
                if (s.Current == null || s.Tun && engine == null) { Reveal(); Navigate(0); return; }
                Run(async () => {
                    try { await Toggle(); }
                    catch { Reveal(); Navigate(0); throw; }
                });
            };
            menu.Opening += delegate {
                power.Text = engine == null ? "开启代理" : "断开连接";
                power.Enabled = !busy;
            };
            menu.Items.Add("打开轻舟").Click += delegate { Reveal(); };
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("退出轻舟").Click += delegate { ExitFromTray(); };
            idleIcon = StatusIcon(false);
            activeIcon = StatusIcon(true);
            tray = new System.Windows.Forms.NotifyIcon { ContextMenuStrip = menu };
            ShowStatus(false);
            tray.MouseClick += (sender, e) => {
                if (e.Button == System.Windows.Forms.MouseButtons.Left) Reveal();
            };
            window.StateChanged += delegate { UpdatePulse(); };
            window.Closed += delegate {
                monitor.Stop();
                tray.Visible = false;
                tray.Dispose();
                menu.Dispose();
                activeIcon.Dispose();
                idleIcon.Dispose();
            };
        }
        readonly StackPanel page;
        readonly TextBox search;
        Settings s = new Settings();
        Engine engine;
        CancellationTokenSource cancellation;
        int? picked;
        bool busy, sorted;
        int tab, editing = -1;
        int Route { get { return s.Tun ? 1 : s.SystemProxy ? 0 : 2; } }

        [STAThread]
        static void Main(string[] args)
        {
            bool owner;
            using (var mutex = new Mutex(true, @"Local\LumaProxy.Portable2", out owner))
            {
                bool background = args.Contains(LoginShortcut.Argument);
                using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LumaProxy.Reveal"))
                {
                    if (!owner) { if (!background) signal.Set(); return; }
                    ServicePointManager.DefaultConnectionLimit = Engine.ParallelTests + 2;
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                    try
                    {
                        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                        var ui = new App { activate = signal };
                        app.MainWindow = ui.window;
                        app.SessionEnding += delegate { ui.exiting = true; };
                        app.Startup += async delegate {
                            try
                            {
                                ui.s = Store.Load();
                                ui.Navigate(0);
                                ui.SetupTray();
                                ui.monitor.Start();
                                if (!background || SystemProxy.Pending) ui.Reveal();
                                else
                                {
                                    new System.Windows.Interop.WindowInteropHelper(ui.window).EnsureHandle();
                                    ui.HideToTray();
                                }
                                if (SystemProxy.Pending && ui.Ask("检测到上次异常退出的记录。是否检查并恢复轻舟设置的系统代理？"))
                                    SystemProxy.Restore();
                                await ui.RefreshUsage(false);
                            }
                            catch
                            {
                                MessageBox.Show("启动失败，请检查本地配置及系统托盘。","轻舟");
                                ui.ExitFromTray();
                            }
                        };
                        app.Run();
                    }
                    catch (Exception ex) { MessageBox.Show("启动失败，请检查程序文件是否完整。\n" + ex.GetBaseException().Message, "轻舟"); }
                }
            }
        }

        public App()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Shell.xaml"))
                window = (Window)XamlReader.Load(stream);
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Luma.ico"))
            {
                var icon = new IconBitmapDecoder(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
                Get<Image>("BrandIcon").Source = window.Icon = icon;
            }
            var scene = Get<Grid>("Scene");
            scene.SizeChanged += delegate {
                scene.Clip = new RectangleGeometry(new Rect(scene.RenderSize), 20, 20);
            };
            page = Get<StackPanel>("Page");
            search = Get<TextBox>("Search");
            search.TextChanged += delegate { DrawNodes(); };
            Get<Button>("Power").Click += delegate {
                if (engine == null && s.Current == null) { Navigate(4); return; }
                Run(Toggle);
            };
            Get<Button>("Test").Click += delegate {
                if (cancellation != null) cancellation.Cancel();
                else if (s.Current != null) Run(() => Measure(false));
            };
            Get<Button>("Retry").Click += delegate { if (s.Current != null) Run(() => Measure(true)); };
            Get<Button>("Fastest").Click += delegate {
                if (!delays.Values.Any(ms => ms >= 0)) return;
                int best = delays.Where(x => x.Value >= 0).OrderBy(x => x.Value).First().Key;
                if (cancellation != null)
                {
                    picked = best;
                    cancellation.Cancel();
                }
                else Run(() => PickFastest(best));
            };
            Get<Button>("Sort").Click += delegate { sorted = !sorted; DrawNodes(); };
            Get<Button>("Add").Click += delegate { Navigate(4); };
            Get<Button>("RefreshUsage").Click += async delegate { await RefreshUsage(true); };
            window.IsVisibleChanged += delegate {
                if (window.IsVisible && tray != null) tray.Visible = false;
                UpdatePulse();
                if (uptime.IsRunning && WindowActive)
                {
                    UpdateDuration();
                    if (tab == 0) UpdateSpeed(engine.Speed);
                }
            };
            monitor.Tick += delegate {
                if (activate != null && activate.WaitOne(0)) Reveal();
                if (uptime.IsRunning)
                {
                    var speed = engine.Speed;
                    RememberSpeed(speed);
                    if (WindowActive)
                    {
                        UpdateDuration();
                        if (tab == 0) UpdateSpeed(speed);
                    }
                }
                if (!busy && engine != null && !engine.Alive)
                    Run(() => { Stop(); DrawHome(); throw new InvalidOperationException("内核意外退出，已停止代理。"); });
            };
            window.Closing += (sender, e) => {
                if (!exiting && tray != null)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                exiting = true;
                monitor.Stop();
                if (cancellation != null) cancellation.Cancel();
                try { Stop(); }
                catch { MessageBox.Show("系统代理恢复失败，请检查 Windows 代理设置。"); }
            };
        }

        T Get<T>(string name) where T : class { return (T)window.FindName(name); }
        static readonly Dictionary<string,Brush> palette = new Dictionary<string,Brush>();
        static Brush Color(string value)
        {
            Brush brush;
            if (!palette.TryGetValue(value,out brush))
            {
                brush = (Brush)new BrushConverter().ConvertFromString(value);
                brush.Freeze();
                palette.Add(value,brush);
            }
            return brush;
        }
        static TextBlock Label(string text, int size = 14, string color = Dark, bool bold = false)
        {
            return new TextBlock { Text = text, Foreground = Color(color), FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        }

        static Button Btn(string title, Action click, string bg = "White", string fg = Dark)
        {
            var b = new Button { Content = title, Background = Color(bg), Foreground = Color(fg) };
            b.Click += delegate { click(); };
            return b;
        }

        static void Put(Panel panel, UIElement item, double top = 0)
        {
            ((FrameworkElement)item).Margin = new Thickness(0, top, 0, 0);
            panel.Children.Add(item);
        }

        static void Right(DockPanel panel, FrameworkElement item)
        {
            DockPanel.SetDock(item, Dock.Right);
            item.Margin = new Thickness(8,0,0,0);
            panel.Children.Add(item);
        }

        static StackPanel Card(Panel parent, string title, string description)
        {
            var box = new StackPanel();
            Put(parent, new Border { Background = Brushes.White, CornerRadius = new CornerRadius(18), Padding = new Thickness(22), BorderBrush = Color("#E9EBF0"), BorderThickness = new Thickness(1), Child = box },
                parent.Children.Count == 0 ? 0 : 12);
            Put(box, Label(title, 17, Dark, true));
            if (description.Length > 0) Put(box, Label(description, 13, Muted), 9);
            return box;
        }

        void Say(string text, bool warning = false)
        {
            var msg = Get<TextBlock>("Message");
            msg.Foreground = Color(warning ? "#AE432D" : Muted);
            msg.Text = text;
            msg.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        bool Ask(string question)
        {
            return MessageBox.Show(window, question, "轻舟", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        }

        void Lock(bool value)
        {
            busy = value;
            Get<StackPanel>("Nodes").IsHitTestVisible = !value;
            foreach (var key in new[] { "Add","Nav","Modes","Routes","Power","Other","Test","Retry","Sort","Search","Fastest" })
                Get<UIElement>(key).IsEnabled = !value;
        }

        async void Run(Func<Task> action)
        {
            if (busy) return;
            Lock(true);
            try { await action(); }
            catch (OperationCanceledException) { Say("操作已取消或请求超时。", true); }
            catch (Exception ex)
            {
                Say(ex is FormatException || ex is InvalidOperationException ? ex.Message :
                    ex is IOException || ex is UnauthorizedAccessException ? "读写失败，请检查目录写入权限和可用空间。" :
                    "请求失败，请检查订阅、网络连接及程序文件。", true);
            }
            finally { Lock(false); }
        }

        void Navigate(int index, int edit = -1)
        {
            bool moving = tab != index && WindowActive && SystemParameters.ClientAreaAnimation;
            tab = index;
            editing = edit;
            Get<StackPanel>("Nav").Children.Clear();
            for (int i = 0; i < Pages.Length; i++)
            {
                int dest = i;
                bool selected = (tab == 4 ? 1 : tab) == i;
                var b = Btn("", () => Navigate(dest), selected ? "#173E3B" : "Transparent");
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                string ink = selected ? "White" : "#546C6B";
                var icon = Label(Symbols[i], 16, ink);
                icon.FontFamily = new FontFamily("Segoe MDL2 Assets");
                row.Children.Add(icon);
                var title = Label(Pages[i], 14, selected ? "White" : ink, selected);
                title.Margin = new Thickness(9,0,0,0);
                row.Children.Add(title);
                b.Content = row;
                b.HorizontalContentAlignment = HorizontalAlignment.Left;
                b.Height = 40;
                b.Padding = new Thickness(15,6,15,6);
                b.Margin = new Thickness(2,0,2,0);
                Get<StackPanel>("Nav").Children.Add(b);
            }
            Get<TextBlock>("Heading").Text = tab == 4 ? (edit < 0 ? "导入链接" : "编辑链接") : Pages[tab];
            Get<DockPanel>("Subhead").Visibility = tab == 0 ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("Add").Visibility = tab < 2 ? Visibility.Visible : Visibility.Collapsed;
            Get<Border>("Badge").Visibility = tab < 2 ? Visibility.Collapsed : Visibility.Visible;
            UpdatePulse();
            Get<Button>("RefreshUsage").Visibility = tab == 1 && s.Profiles.Any(p => !p.IsSingle) ? Visibility.Visible : Visibility.Collapsed;
            Get<DockPanel>("Home").Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<ScrollViewer>("Other").Visibility = tab == 0 ? Visibility.Collapsed : Visibility.Visible;
            Get<ScrollViewer>("Other").ScrollToTop();
            page.Children.Clear();
            Say("");
            if (tab == 0) DrawHome();
            if (tab == 1) DrawProfiles();
            if (tab == 2) DrawDomains();
            if (tab == 3) DrawSettings();
            if (tab == 4) DrawEditor();
            if (moving)
            {
                var view = Get<Grid>("Body");
                var shift = new TranslateTransform();
                view.RenderTransform = shift;
                var time = TimeSpan.FromMilliseconds(185);
                shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(7, 0, time) {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
                });
                view.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.54, 1, time) { FillBehavior = FillBehavior.Stop });
            }
        }

        void Segments(string key, string[] labels, int selected, Action<int> click)
        {
            var panel = Get<UniformGrid>(key);
            panel.Children.Clear();
            for (int i = 0; i < labels.Length; i++)
            {
                int choice = i;
                var b = Btn(labels[i], () => click(choice), i == selected ? "White" : "Transparent", i == selected ? Dark : Muted);
                if (key == "Modes") b.ToolTip = new[] {
                    s.DomesticDirect ? "国内域名和 IP、局域网及指定应用和域名直连" : ".cn、局域网及指定应用和域名直连",
                    "私有 IP 及指定应用和域名直连", "所有流量直连"
                }[i];
                b.Padding = new Thickness(3,5,3,5);
                if (i == selected)
                {
                    b.BorderThickness = new Thickness(1);
                    b.BorderBrush = Color("#D8E6E4");
                }
                b.FontWeight = i == selected ? FontWeights.SemiBold : FontWeights.Normal;
                panel.Children.Add(b);
            }
        }

        void UpdateDuration()
        {
            var t = uptime.Elapsed;
            Get<TextBlock>("Duration").Text = Get<TextBlock>("Elapsed").Text =
                ((int)t.TotalHours).ToString("00") + t.ToString(@"\:mm\:ss");
        }

        internal static string Rate(long bytes)
        {
            return SubscriptionUsage.Size(bytes, true) + "/s";
        }

        readonly Queue<TrafficSample> history = new Queue<TrafficSample>(30);

        void RememberSpeed(TrafficSample speed)
        {
            if (speed == null) { history.Clear(); return; }
            if (history.Count >= 30) history.Dequeue();
            history.Enqueue(speed);
        }

        void DrawTrace(string name, Func<TrafficSample,long> select)
        {
            var trace = Get<System.Windows.Shapes.Path>(name + "Trace");
            var area = Get<System.Windows.Shapes.Path>(name + "Area");
            if (history.Count == 0) { trace.Data = area.Data = null; return; }
            double peak = Math.Max(1024L,history.Max(select));
            var points = history.Select((sample,index) =>
                new Point(1 + (30 - history.Count + index) * 127.0 / 29,33 - 30 * select(sample) / peak)).ToArray();
            var line = new StreamGeometry();
            var fill = new StreamGeometry();
            using (var stroke = line.Open())
            using (var surface = fill.Open())
            {
                stroke.BeginFigure(points[0],false,false);
                surface.BeginFigure(new Point(points[0].X,35),true,true);
                foreach (var point in points)
                {
                    stroke.LineTo(point,true,true);
                    surface.LineTo(point,true,true);
                }
                surface.LineTo(new Point(128,35),true,true);
            }
            line.Freeze();
            fill.Freeze();
            trace.Data = line;
            area.Data = fill;
        }

        void UpdateSpeed(TrafficSample speed)
        {
            DrawTrace("Down",sample => sample.Down);
            DrawTrace("Up",sample => sample.Up);
            Get<TextBlock>("Download").Text = speed == null ? "—" : Rate(speed.Down);
            Get<TextBlock>("Upload").Text = speed == null ? "—" : Rate(speed.Up);
        }

        bool pulsing, runningStatus, sweeping;
        bool WindowActive { get { return window.IsVisible && window.WindowState != WindowState.Minimized; } }

        void UpdatePulse()
        {
            bool active = tab == 0 && WindowActive;
            bool sweep = active && cancellation != null && Get<Viewbox>("TestProgress").Visibility == Visibility.Visible;
            if (sweep != sweeping)
            {
                sweeping = sweep;
                var shift = (TranslateTransform)Get<Border>("TestSweep").RenderTransform;
                shift.BeginAnimation(TranslateTransform.XProperty, sweep ?
                    new DoubleAnimation(-320,1000,TimeSpan.FromMilliseconds(1450)) { RepeatBehavior = RepeatBehavior.Forever } : null);
            }
            bool animate = runningStatus && active && SystemParameters.ClientAreaAnimation;
            if (animate == pulsing) return;
            pulsing = animate;
            var halo = Get<System.Windows.Shapes.Ellipse>("Halo");
            var scale = (ScaleTransform)halo.RenderTransform;
            var period = TimeSpan.FromMilliseconds(1650);
            var grow = animate ? new DoubleAnimation(.76, 1, period) { RepeatBehavior = RepeatBehavior.Forever } : null;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            halo.BeginAnimation(UIElement.OpacityProperty, animate ?
                new DoubleAnimation(.5, 0, period) { RepeatBehavior = RepeatBehavior.Forever } : null);
        }

        void ShowStatus(bool running, bool starting = false)
        {
            string status = starting ? "正在启动" : running ? "运行中" : "已停止";
            string detail = running ? Routes[Route] + "  ·  " + Modes[s.Mode] : "";
            var timer = Get<TextBlock>("Duration");
            timer.Visibility = Get<Border>("ClockBadge").Visibility = Get<TextBlock>("Elapsed").Visibility = Get<StackPanel>("Rates").Visibility =
                running ? Visibility.Visible : Visibility.Collapsed;
            runningStatus = running;
            UpdatePulse();
            if (!running) history.Clear();
            UpdateSpeed(running && engine != null ? engine.Speed : null);
            Get<Viewbox>("Veil").Visibility = running ? Visibility.Collapsed : Visibility.Visible;
            if (running) UpdateDuration();
            Get<Border>("Badge").Background = Color(running ? "#E1F6F1" : "#F0F2F6");
            Get<System.Windows.Shapes.Ellipse>("Lamp").Fill = Color(starting ? "#E2972C" : running ? "#0E897D" : "#919CB0");
            var indicator = Get<TextBlock>("Indicator");
            indicator.Text = status;
            indicator.Foreground = Color(running ? "#076D64" : "#637188");
            Get<TextBlock>("State").Text = status;
            var button = Get<Button>("Power");
            Get<TextBlock>("PowerText").Text = starting ? "启动中…" : running ? "断开连接" : s.Current == null ? "导入链接" : "开启代理";
            Get<System.Windows.Shapes.Ellipse>("PowerRing").Fill = Color(running ? "#CBF1EA" : "#EAF1F0");
            button.Background = Color(running ? Accent : "#173E3B");
            button.Foreground = Brushes.White;
            window.Title = "轻舟   ·   " + status + (running ? "   ·   " + detail : "");
            if (tray != null)
            {
                tray.Icon = running ? activeIcon : idleIcon;
                tray.Text = window.Title;
            }
        }

        void DrawHome(bool redraw = true)
        {
            var p = s.Current;
            ShowStatus(engine != null && engine.Alive);
            Get<TextBlock>("Current").Text = p == null ? "添加订阅或节点" : (string)p.Current["tag"];
            Get<TextBlock>("Current").ToolTip = (p == null ? "HTTP + SOCKS" : (string)p.Current["tag"] + "   ·   " + p.Name) + "   ·   " + Routes[Route] + "   ·   " + s.Port;
            DrawPlan();
            Segments("Modes", Modes, s.Mode, i => Run(() => Choose(i, true)));
            Segments("Routes", Routes, Route, i => {
                if (!Stopped()) return;
                s.Tun = i == 1;
                s.SystemProxy = i == 0;
                DrawHome();
            });
            if (redraw) DrawNodes();
            Explain();
        }

        void Explain()
        {
            if (s.Tun && engine == null) Say("虚拟网卡会改变系统路由，需要管理员权限。仅本次运行有效。");
            else if (s.Mode == 2) Say("直连模式下，流量不经过所选节点。");
            else Say("");
        }

        void DrawNodes()
        {
            var parent = Get<StackPanel>("Nodes");
            parent.Children.Clear();
            readings.Clear();
            markers.Clear();
            bars.Clear();
            tiles.Clear();
            titles.Clear();
            var p = s.Current;
            var sort = Get<Button>("Sort");
            UpdateTestButtons();
            sort.Content = sorted ? "默认顺序" : "按延迟";
            sort.Visibility = ((Grid)search.Parent).Visibility = Get<Button>("Test").Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("Count").Text = p == null ? "节点" : "节点   " + p.Nodes.Count;
            if (p == null)
            {
                var box = Card(parent, "还没有可用节点", "导入 HTTPS 订阅或 SOCKS5 节点后即可测速。导入不会自动开启代理。");
                var link = Btn("＋   导入链接", () => Navigate(4), Accent, "White");
                link.HorizontalAlignment = HorizontalAlignment.Left;
                Put(box, link, 18);
                return;
            }
            var items = Enumerable.Range(0, p.Nodes.Count).Where(i =>
                ((string)p.Nodes[i]["tag"]).IndexOf(search.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
            if (sorted) items = items.OrderBy(i => delays.ContainsKey(i) && delays[i] >= 0 ? delays[i] : int.MaxValue);
            Grid row = null;
            int n = 0;
            foreach (int index in items)
            {
                if (n % 2 == 0)
                {
                    row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    Put(parent, row, n == 0 ? 0 : 9);
                }
                bool selected = index == p.Selected;
                var node = p.Nodes[index];
                var button = Btn("", () => Run(() => Choose(index, false)), selected ? "#E6F7F3" : "White");
                button.Margin = new Thickness(n % 2 == 0 ? 0 : 5,0,n % 2 == 0 ? 5 : 0,0);
                Grid.SetColumn(button, n++ % 2);
                button.Height = 54;
                button.BorderThickness = new Thickness(1);
                button.BorderBrush = Color(selected ? "#63BDB1" : "#E2ECEA");
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                var content = new DockPanel();
                var mark = new Border {
                    CornerRadius = new CornerRadius(9), Width = 17, Height = 17, BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,11,0),
                    Child = new System.Windows.Shapes.Path {
                        Stroke = Brushes.White, StrokeThickness = 1.7, StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                        Data = Geometry.Parse("M1 4 L4 7 L9 1")
                    }
                };
                markers[index] = mark;
                SetMarker(mark,selected);
                content.Children.Add(mark);
                var signal = new System.Windows.Shapes.Path { Width = 15, Height = 13, VerticalAlignment = VerticalAlignment.Center };
                bars[index] = signal;
                Right(content,signal);
                var latency = Label("", 13, Muted);
                latency.Margin = new Thickness(6,0,0,0);
                readings[index] = latency;
                Reading(index);
                Right(content, latency);
                var title = Label((string)node["tag"], 14, selected ? "#076D64" : Dark, selected);
                title.TextWrapping = TextWrapping.NoWrap;
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                tiles[index] = button;
                titles[index] = title;
                button.ToolTip = (string)node["tag"] + "   ·   " + ((string)node["type"]).ToUpperInvariant();
                content.Children.Add(title);
                button.Content = content;
                row.Children.Add(button);
            }
            if (n == 0) Put(parent, Label("没有找到匹配的节点。", 14, Muted), 18);
        }

        static void SetMarker(Border mark, bool selected)
        {
            mark.BorderBrush = Color(selected ? Accent : "#CEDAE3");
            mark.Background = selected ? mark.BorderBrush : Brushes.White;
            mark.Child.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
        }

        static readonly Geometry[] Strength = {
            Geometry.Parse("M2 2L12 12 M12 2L2 12"),
            Geometry.Parse("M1 9h2v4h-2z M5 6h2v7h-2z"),
            Geometry.Parse("M1 9h2v4h-2z M5 6h2v7h-2z M9 3h2v10h-2z"),
            Geometry.Parse("M1 9h2v4h-2z M5 6h2v7h-2z M9 3h2v10h-2z M13 0h2v13h-2z")
        };

        void Reading(int i)
        {
            if (!readings.ContainsKey(i)) return;
            var b = readings[i];
            int ms;
            bool known = delays.TryGetValue(i,out ms);
            b.Text = !known ? "—" : ms == Engine.DnsFailure ? "DNS 失败" : ms == Engine.TimedOut ? "超时" : ms == Engine.ApiError ? "接口错误" : ms < 0 ? "不可达" : ms + " ms";
            b.FontWeight = FontWeights.SemiBold;
            Measurement result;
            b.ToolTip = !known ? "尚未测速" : ms == Engine.DnsFailure ? "系统无法解析节点服务器域名，请检查订阅是否有效。" :
                ms < 0 ? "延迟测试未成功，请检查节点、网络或测试目标。" :
                measurements.TryGetValue(i,out result) ? result.Description : "经节点发出请求的延迟";
            b.Foreground = Color(!known ? "#95A5B5" : ms < 0 ? "#B64A3A" : ms >= Measurement.Slow ? "#A76316" : "#08786B");
            var signal = bars[i];
            signal.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
            signal.Data = Strength[ms < 0 ? 0 : ms >= Measurement.Slow ? 1 : ms > 120 ? 2 : 3];
            signal.Fill = ms < 0 ? null : b.Foreground;
            signal.Stroke = ms < 0 ? b.Foreground : null;
            signal.StrokeThickness = ms < 0 ? 1.5 : 0;
        }

        bool Stopped()
        {
            if (engine == null) return true;
            Say("请先在连接页断开代理，再修改此项。切换节点和模式无需断开。", true);
            return false;
        }

        void SelectTile(int i, bool selected)
        {
            if (!tiles.ContainsKey(i)) return;
            var brush = new SolidColorBrush(((SolidColorBrush)tiles[i].Background).Color);
            tiles[i].Background = brush;
            var end = ((SolidColorBrush)Color(selected ? "#E6F7F3" : "White")).Color;
            if (SystemParameters.ClientAreaAnimation)
                brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(end, TimeSpan.FromMilliseconds(155)));
            else brush.Color = end;
            titles[i].Foreground = Color(selected ? "#076D64" : Dark);
            tiles[i].BorderBrush = Color(selected ? "#63BDB1" : "#E2ECEA");
            titles[i].FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            SetMarker(markers[i],selected);
        }

        async Task Choose(int index, bool mode)
        {
            if (!mode && index == s.Current.Selected || mode && index == s.Mode) return;
            if (engine != null) await engine.Change(index, mode);
            if (mode) s.Mode = index;
            else
            {
                SelectTile(s.Current.Selected, false);
                s.Current.Selected = index;
                SelectTile(index, true);
            }
            DrawHome(false);
            Store.Save(s);
        }

        void Stop()
        {
            var previous = engine;
            engine = null;
            uptime.Reset();
            ShowStatus(false);
            if (previous != null) previous.Dispose();
        }

        async Task Toggle()
        {
            if (engine != null) { Stop(); DrawHome(); return; }
            if (s.Tun && !Ask("虚拟网卡将接管系统路由，可能与其他 VPN 冲突。请确认有使用权限且没有其他 VPN 在运行。继续吗？")) return;
            string previous = s.SystemProxy && !s.Tun ? SystemProxy.Current() : null;
            if (s.Tun && SystemProxy.Current() != null)
                throw new InvalidOperationException("虚拟网卡与已有系统代理冲突，请先断开系统代理。");
            int original = s.Port;
            int port = Engine.AvailablePort(original);
            if (port != original || previous != null)
            {
                Reveal();
                string prompt = port == original ? "" : "端口 " + original + " 已被占用，将改用 " + port + " 并保存。\n";
                if (previous != null)
                    prompt += "临时将 Windows 系统代理从 " + previous + " 切换到 127.0.0.1:" + port +
                        "。断开时会恢复原设置，请保持原代理运行。\n";
                if (!Ask(prompt + "继续连接吗？")) return;
            }
            Say("正在启动内核…");
            ShowStatus(false, true);
            engine = new Engine();
            try
            {
                s.Port = port;
                await engine.Start(s, false, previous);
                uptime.Restart();
                Store.Save(s);
            }
            catch { s.Port = original; Stop(); DrawHome(); throw; }
            DrawHome();
        }

        void UpdateTestButtons()
        {
            Get<Button>("Fastest").Visibility = delays.Values.Any(ms => ms >= 0) ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("Retry").Visibility = s.Current != null && delays.Count > 0 &&
                (delays.Count < s.Current.Nodes.Count || delays.Values.Any(ms => ms < 0)) ? Visibility.Visible : Visibility.Collapsed;
        }

        async Task PickFastest(int best)
        {
            search.Clear();
            await Choose(best,false);
            if (tiles.ContainsKey(best)) tiles[best].BringIntoView();
            Say("已选择当前实测延迟最低的节点    " + delays[best] + " ms");
        }

        internal static int[] TestQueue(int count, Dictionary<int,int> results, bool retry)
        {
            return Enumerable.Range(0,count).Where(i => !retry || !results.ContainsKey(i) || results[i] < 0).ToArray();
        }

        void SetProgress(double value)
        {
            var fill = (ScaleTransform)Get<Border>("TestFill").RenderTransform;
            double from = fill.ScaleX;
            fill.ScaleX = value;
            fill.BeginAnimation(ScaleTransform.ScaleXProperty,
                value > from && WindowActive ?
                new DoubleAnimation(from,value,TimeSpan.FromMilliseconds(160)) {
                    DecelerationRatio = .7, FillBehavior = FillBehavior.Stop
                } : null);
        }

        async Task Measure(bool retry)
        {
            int count = s.Current.Nodes.Count;
            int[] queue = TestQueue(count,delays,retry)
                .OrderBy(i => i == s.Current.Selected ? 0 : readings.ContainsKey(i) ? 1 : 2).ToArray();
            if (queue.Length == 0) return;
            picked = null;
            var test = Get<Button>("Test");
            var fastest = Get<Button>("Fastest");
            var progress = Get<Viewbox>("TestProgress");
            var cancel = cancellation = new CancellationTokenSource();
            var token = cancel.Token;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var results = new ConcurrentQueue<KeyValuePair<int,Measurement>>();
            int done = 0, usable = 0;
            Action report = () => Say((retry ? "正在补测" : "正在测速") +
                "    " + done + " / " + queue.Length + "    ·    本轮可用 " + usable);
            try
            {
                SetProgress(0);
                progress.Visibility = Visibility.Visible;
                UpdatePulse();
                fastest.Visibility = Get<Button>("Retry").Visibility = Visibility.Collapsed;
                test.Content = "取消测速";
                test.IsEnabled = true;
                report();
                foreach (int id in queue)
                {
                    delays.Remove(id);
                    measurements.Remove(id);
                    TextBlock label;
                    if (!readings.TryGetValue(id,out label)) continue;
                    label.Text = "测速中";
                    label.ToolTip = null;
                    label.Foreground = Color(Muted);
                    bars[id].Visibility = Visibility.Collapsed;
                }
                await Dispatcher.Yield(DispatcherPriority.Background);
                bool legacy = s.Current.NodeResolver == null;
                var active = engine;
                var work = Task.Run(async () => {
                    if (token.IsCancellationRequested) return;
                    using (var temporary = active == null ? new Engine() : null)
                    {
                        var runner = active ?? temporary;
                        if (temporary != null) await runner.Start(s,true);
                        await new TestWindow().Run(queue, i => runner.Delay(i,token,retry),
                            (i,result) => results.Enqueue(new KeyValuePair<int,Measurement>(i,result)), cancel);
                    }
                });
                do
                {
                    if (!work.IsCompleted) await Task.WhenAny(work,Task.Delay(40));
                    int before = done;
                    KeyValuePair<int,Measurement> item;
                    while (done - before < 8 && results.TryDequeue(out item))
                    {
                        measurements[item.Key] = item.Value;
                        delays[item.Key] = item.Value.Value;
                        if (item.Value.Value >= 0) usable++;
                        Reading(item.Key);
                        done++;
                    }
                    if (done != before)
                    {
                        if (usable > 0 && !fastest.IsEnabled)
                        {
                            fastest.Visibility = Visibility.Visible;
                            fastest.IsEnabled = true;
                        }
                        SetProgress((double)done / queue.Length);
                        report();
                    }
                    if (!results.IsEmpty) await Dispatcher.Yield(DispatcherPriority.Background);
                } while (!work.IsCompleted || !results.IsEmpty);
                await work;
                if (token.IsCancellationRequested)
                {
                    if (picked.HasValue) await PickFastest(picked.Value);
                    else Say("已取消测速，保留已测结果。");
                    return;
                }
                int failedDns = delays.Values.Count(v => v == Engine.DnsFailure);
                int ok = delays.Values.Count(v => v >= 0);
                if (legacy && ok > 0 && !string.IsNullOrEmpty(s.Current.NodeResolver)) Store.Save(s);
                Say("测速完成    可用 " + ok + " / " + count + "    ·    " + elapsed.Elapsed.TotalSeconds.ToString("0.0") + " 秒" +
                    (failedDns == 0 ? "" : "    ·    " + failedDns + " 个节点域名无法解析"), ok == 0);
                if (sorted) DrawNodes();
            }
            finally
            {
                foreach (int id in queue) if (!delays.ContainsKey(id)) Reading(id);
                UpdateTestButtons();
                progress.Visibility = Visibility.Hidden;
                SetProgress(0);
                UpdatePulse();
                test.Content = "全部测速";
                cancellation.Dispose();
                cancellation = null;
            }
        }
    }
}
