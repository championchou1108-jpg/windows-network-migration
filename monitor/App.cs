using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace OpenAIProxyMonitor
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 1 && args[0] == "--exit")
            {
                try { using (var signal = EventWaitHandle.OpenExisting(@"Local\OpenAIProxyMonitor.Exit")) signal.Set(); }
                catch (WaitHandleCannotBeOpenedException) { }
                return 0;
            }
            if (args.Length == 2 && args[0].StartsWith("--", StringComparison.Ordinal))
            {
                try { return Diagnostic(args[0], args[1]); }
                catch (Exception error)
                {
                    File.WriteAllText(args[1], new JavaScriptSerializer().Serialize(new { error = error.Message }), Encoding.UTF8);
                    return 1;
                }
            }
            bool first;
            using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OpenAIProxyMonitor.Show"))
            using (var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OpenAIProxyMonitor.Exit"))
            using (var mutex = new Mutex(true, @"Local\OpenAIProxyMonitor.Widget", out first))
            {
                if (!first) { showSignal.Set(); return 0; }
                using (var window = new MonitorWindow(false))
                {
                    // The message target exists even when the widget starts in the tray.
                    var handle = window.Handle;
                    var registration = ThreadPool.RegisterWaitForSingleObject(showSignal, delegate
                    {
                        try { window.BeginInvoke(new Action(window.ShowWidget)); }
                        catch (InvalidOperationException) { }
                    }, null, Timeout.Infinite, false);
                    var exitRegistration = ThreadPool.RegisterWaitForSingleObject(exitSignal, delegate
                    {
                        try { window.BeginInvoke(new Action(window.ExitWidget)); }
                        catch (InvalidOperationException) { }
                    }, null, Timeout.Infinite, true);
                    try
                    {
                        if (args.Length == 1 && args[0] == "--tray")
                        {
                            using (var context = new ApplicationContext())
                            {
                                context.MainForm = window;
                                window.BeginInvoke(new Action(async () => await window.BeginMonitoring()));
                                Application.Run(context);
                            }
                        }
                        else Application.Run(window);
                    }
                    finally { registration.Unregister(null); exitRegistration.Unregister(null); }
                }
            }
            return 0;
        }

        private static int Diagnostic(string mode, string output)
        {
            object result;
            if (mode == "--preview-ripple" || mode == "--preview-ripple-panel")
            {
                using (var form = new MonitorWindow(true))
                {
                    bool strip = mode == "--preview-ripple";
                    if (strip) form.ToggleCompact();
                    form.Location = new Point(-form.Width - 80, -form.Height - 80);
                    form.Show();
                    form.SetHover(true);
                    Application.DoEvents();
                    using (var controls = new Bitmap(form.Width, form.Height))
                    using (var material = GlassBackdrop.Render(controls.Size, strip))
                    using (var surface = new Bitmap(form.Width, form.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                    using (var sheet = new Bitmap(form.Width * (strip ? 4 : 2), form.Height * (strip ? 7 : 1)))
                    using (var graphics = Graphics.FromImage(sheet))
                    {
                        form.DrawToBitmap(controls, new Rectangle(Point.Empty, controls.Size));
                        controls.MakeTransparent(MonitorWindow.ClearColor);
                        var trail = new RippleTrail();
                        var reflection = new EdgeReflection();
                        var refraction = new GlassRefraction(material, strip);
                        float x = form.Width * .11f, y = form.Height * .45f;
                        for (int i = 0; i < 28; i++)
                        {
                            if (i < 13)
                            {
                                x = form.Width * (.11f + i * .048f);
                                y = form.Height * (.48f + .19f * (float)Math.Sin(i * .55));
                            }
                            else if (i < 17)
                            {
                                x -= form.Width * .039f;
                                y += form.Height * .05f;
                            }
                            var pointer = strip ? new PointF(x, y) : new PointF(form.Width * .89f, 68 + Math.Min(i, 15) * 4);
                            trail.Advance(pointer, i < 24, .033, form.Width / (float)(strip ? MonitorWindow.StripWidth : MonitorWindow.PanelWidth));
                            reflection.Advance(pointer, i < 24, .033);
                            if (!strip && i != 0 && i != 13) continue;
                            GlassBackdrop.Compose(surface, material, strip, reflection, refraction, trail);
                            using (var layer = Graphics.FromImage(surface)) layer.DrawImageUnscaled(controls, 0, 0);
                            graphics.DrawImageUnscaled(surface, strip ? i % 4 * form.Width : i == 0 ? 0 : form.Width,
                                strip ? i / 4 * form.Height : 0);
                        }
                        sheet.Save(output, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                return 0;
            }
            if (mode == "--preview" || mode == "--preview-strip" || mode == "--preview-hover" || mode == "--preview-strip-hover")
            {
                using (var form = new MonitorWindow(true))
                {
                    bool compact = mode.Contains("strip");
                    bool hover = mode.EndsWith("hover", StringComparison.Ordinal);
                    if (compact) form.ToggleCompact();
                    form.Location = new Point(-form.Width - 80, -form.Height - 80);
                    form.Show();
                    form.PerformLayout();
                    Application.DoEvents();
                    form.SetHover(hover);
                    using (var bitmap = new Bitmap(form.Width, form.Height))
                    {
                        form.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                        bitmap.MakeTransparent(MonitorWindow.ClearColor);
                        using (var glass = GlassBackdrop.Render(bitmap.Size, compact))
                        {
                            using (var graphics = Graphics.FromImage(glass)) graphics.DrawImageUnscaled(bitmap, 0, 0);
                            glass.Save(output, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                }
                return 0;
            }
            if (mode == "--preview-history")
            {
                using (var form = new MonitorWindow(true))
                {
                    form.Location = new Point(-form.Width - 80, -form.Height - 80);
                    form.Show();
                    Application.DoEvents();
                    form.ShowHistoryPreview();
                    using (var bitmap = new Bitmap(form.Width, form.Height))
                    {
                        form.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                        bitmap.MakeTransparent(MonitorWindow.ClearColor);
                        using (var background = GlassBackdrop.Render(bitmap.Size, false))
                        {
                            using (var graphics = Graphics.FromImage(background)) graphics.DrawImageUnscaled(bitmap, 0, 0);
                            background.Save(output, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                }
                return 0;
            }
            if (mode == "--self-test") result = Checks.Run();
            else if (mode == "--ui-test")
            {
                using (var form = new MonitorWindow(true))
                {
                    form.Location = new Point(-form.Width - 80, -form.Height - 80);
                    form.Show();
                    Application.DoEvents();
                    result = form.ValidateUi();
                }
            }
            else
            {
                var monitor = new LocalMonitor();
                var reading = monitor.Read(CancellationToken.None).GetAwaiter().GetResult();
                if (mode == "--probe-smoke")
                {
                    if (reading.Roster == null || !reading.Roster.Nodes.Contains(reading.Roster.Selected))
                        throw new InvalidOperationException("当前节点不可探测");
                    var catalog = ProbeSubscriptions.Read();
                    var source = catalog.Items.First(p => p.Id == reading.Roster.ProfileId);
                    var score = new NodeScore { Node = reading.Roster.Selected, ProviderId = source.Id, Subscription = source.Name, Samples = new int[6] };
                    LongProbe.Run(reading.Roster, catalog, new[] { score }, new FileProgress(output + ".progress.jsonl"), 8, 4, CancellationToken.None).GetAwaiter().GetResult();
                    result = score;
                }
                else if (mode == "--inventory")
                {
                    if (reading.Roster == null) throw new InvalidOperationException("Clash 当前不可读");
                    var catalog = ProbeSubscriptions.Read();
                    using (var core = LongProbe.IsolatedCore.Start(reading.Roster.Pipe, catalog, new NodeScore[0], CancellationToken.None).GetAwaiter().GetResult())
                    {
                        var nodes = monitor.Clash.ReadProbeNodes(core.Pipe, catalog, CancellationToken.None).GetAwaiter().GetResult();
                        var selected = nodes.FirstOrDefault(n => n.ProviderId == reading.Roster.ProfileId && n.Node == reading.Roster.Selected);
                        var selectedDelay = selected == null ? null : monitor.Clash.Check(core.Pipe, selected.Node,
                            "https://chatgpt.com" + LongProbe.CodexPath, "405", CancellationToken.None, selected.ProviderId).GetAwaiter().GetResult();
                        result = new { total = nodes.Length, profiles = catalog.Items.Select(p => new { p.Id, count = nodes.Count(n => n.ProviderId == p.Id) }),
                            sameNames = nodes.GroupBy(n => n.Node).Count(g => g.Count() > 1), selectedDelay };
                    }
                }
                else if (mode == "--rank" || mode == "--rank-smoke" || mode == "--direct-smoke" || mode == "--mixed-smoke")
                {
                    var initial = mode == "--direct-smoke" ? null : reading.Roster;
                    if (initial == null && !reading.CanProbeDirect) throw new InvalidOperationException("暂无可确认的测速线路");
                    bool full = mode == "--rank";
                    var rank = new Ranker(monitor.Clash).Run(initial, new FileProgress(output + ".progress.jsonl"), CancellationToken.None, full ? 300 : 12,
                        full ? 15 : 4, reading.CanProbeDirect, mode == "--mixed-smoke").GetAwaiter().GetResult();
                    if (full) RankingStore.Save(rank);
                    result = new { selected = initial == null ? null : initial.Selected, group = rank.Group, ranking = rank };
                }
                else if (mode == "--inspect") result = new {
                    internet = reading.Internet, core = reading.Roster != null, codex = reading.CanReadCodex,
                    nodes = reading.Roster == null ? 0 : reading.Roster.Nodes.Length,
                    selected = reading.Roster == null ? null : reading.Roster.Selected,
                    observed = reading.Connections.Length,
                    routes = reading.Connections.Select(c => c.Route).Distinct().ToArray(),
                    directAvailable = reading.CanReadDirect,
                    directProbe = reading.CanProbeDirect,
                    directSockets = reading.DirectConnections.Length,
                    directCounters = reading.DirectConnections.Count(c => c.HasCounters),
                    directReadBytes = reading.DirectConnections.Where(c => c.HasCounters).Sum(c => c.Download),
                    directSentBytes = reading.DirectConnections.Where(c => c.HasCounters).Sum(c => c.Upload),
                    stored = RankingStore.Read() != null,
                    modelRoutesReadable = reading.CanReadModelRoutes,
                    lastModelProbe = reading.LastModelProbe,
                    desktopModelCaptureActive = reading.DesktopModelCaptureActive,
                    modelRoutes = reading.ModelRoutes.Select(r => new { r.Title, r.ThreadId, r.Selected, r.SelectionSource, r.Requested, r.Reported, r.ResponseBodyModel, r.LastResponseBodyModel, r.LastResponseBodyAt, r.Evidence, r.State, r.Changed, r.At }).ToArray(),
                    incidents = reading.CodexIncidents.Concat(reading.NetworkIncidents).OrderByDescending(f => f.At)
                        .Select(f => new { time = f.At.ToLocalTime().ToString("MM-dd HH:mm:ss"), f.Node, f.TargetHost,
                            f.Status, f.Stage, f.Description, f.ConversationTitle, f.ConversationId, f.Detail, f.Evidence, f.RecoveredAt }).ToArray()
                };
                else throw new ArgumentException("未知诊断参数");
            }
            File.WriteAllText(output, new JavaScriptSerializer().Serialize(result), Encoding.UTF8);
            return 0;
        }

        private sealed class FileProgress : IProgress<ProbeProgress>
        {
            private readonly string file;
            private readonly object gate = new object();
            public FileProgress(string path) { file = path; }
            public void Report(ProbeProgress value)
            {
                var serializer = new JavaScriptSerializer();
                var json = serializer.Serialize(new { time = DateTime.UtcNow, stage = value.Stage, end = value.EndsUtc,
                    value.Screened, value.PassedScreen,
                    counts = (value.Scores ?? new NodeScore[0]).Take(value.IsScreening ? 5 : int.MaxValue)
                        .Select(s => new { s.Node, s.Screening, s.LongCount, s.LongPassed, s.LinkState, s.Connections }).ToArray() });
                lock (gate) File.AppendAllText(file, json + Environment.NewLine, Encoding.UTF8);
            }
        }
    }

    internal sealed class MonitorWindow : Form
    {
        internal const int PanelWidth = 400, PanelHeight = 534, StripWidth = 288, StripHeight = 53;
        public static readonly Color ClearColor = Color.FromArgb(255, 0, 255);
        private static readonly Color Ink = Color.FromArgb(249, 250, 252);
        private static readonly Color Subtle = Color.FromArgb(206, 212, 224);
        private static readonly Color Accent = Color.FromArgb(201, 211, 252);
        private static readonly Color Good = Color.FromArgb(156, 225, 193);
        private static readonly Color Warning = Color.FromArgb(255, 205, 162);
        private readonly Label summary, actual, evidence, progress, rankInfo, statusDot, stripLine;
        private readonly Label downValue, upValue, downUnit, upUnit, stripDot, stripDown, stripUp;
        private readonly Button rankButton, hideButton, expandButton, historyButton, allRanksButton, modelButton;
        private ModelRouteDetails modelDetails;
        private readonly Label listTitle;
        private readonly Control[] expanded, strip;
        private readonly Label[,] rankRows = new Label[5, 3];
        private readonly Button[] incidentButtons = new Button[5];
        private NodeFault[] displayedIncidents = new NodeFault[0];
        private IncidentDetails incidentDetails;
        private readonly string[] previousRanks = new string[5];
        private readonly TrafficTrend trend;
        private readonly ToolTip tips = new ToolTip();
        private readonly NotifyIcon tray;
        private readonly Icon trayIcon;
        private readonly ContextMenuStrip trayMenu;
        private readonly ContextMenuStrip widgetMenu;
        private readonly GlassBackdrop glass = new GlassBackdrop();
        private readonly System.Windows.Forms.Timer timer;
        private readonly System.Windows.Forms.Timer hoverTimer;
        private readonly System.Windows.Forms.Timer motionTimer;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly LocalMonitor monitor;
        private readonly Ranker ranker;
        private readonly TimeoutGate timeoutGate = new TimeoutGate();
        private readonly bool preview;
        private bool reading, exiting, compact, closeAfterProbe, hovering, showHistory, showNetworkHistory;
        private Reading latest;
        private Ranking lastRank;
        private DateTime lastRankingWrite;
        private ProbeProgress running;
        private ProbeProgress currentScreen;
        private RankingDetails rankingDetails;
        private CancellationTokenSource probing;
        private enum TrafficView { Automatic, Direct, Clash }
        private TrafficView trafficView;
        private bool? trendIsDirect;
        private readonly TrafficRates directRates = new TrafficRates(), clashRates = new TrafficRates();
        private DateTime lastFault = DateTime.MinValue;
        private Size fullSize, stripSize;
        private int rowStart, rowHeight, motionFrame;
        private DateTime motionStarted;
        private readonly int[] rankOffset = new int[5];
        private Point? pressedAt;

        protected override bool ShowWithoutActivation { get { return true; } }

        public MonitorWindow(bool previewOnly)
        {
            preview = previewOnly;
            Text = "OpenAI 转发";
            Font = new Font("Microsoft YaHei UI", 10F);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            BackColor = ClearColor;
            TransparencyKey = ClearColor;
            ForeColor = Ink;
            FormBorderStyle = FormBorderStyle.None;
            ControlBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ClientSize = new Size(PanelWidth, PanelHeight);

            statusDot = Put("●", 21, 18, 22, 28, 9, Accent, true);
            actual = Put("等待线路观测", 46, 12, 280, 40, 16, Ink, true);
            actual.Cursor = Cursors.SizeAll;
            actual.MouseDown += MoveWindow;
            hideButton = MakeButton("⌃", 340, 13, 40, 34, false);
            hideButton.AccessibleName = "收起到流量条";
            tips.SetToolTip(hideButton, "收起 (Esc)");
            hideButton.Click += delegate { ToggleCompact(); };
            summary = Put("正在读取本机网络", 22, 53, 176, 24, 10, Subtle, false);
            evidence = Put("", 201, 53, 179, 24, 10, Subtle, false);
            evidence.TextAlign = ContentAlignment.MiddleRight;

            Put("下载", 22, 91, 168, 20, 10, Subtle, false);
            Put("上传", 204, 91, 168, 20, 10, Subtle, false);
            downValue = Put("—", 22, 114, 116, 51, 26, Ink, true);
            upValue = Put("—", 204, 114, 116, 51, 26, Ink, true);
            downUnit = Put("", 140, 133, 54, 24, 10, Subtle, false);
            upUnit = Put("", 322, 133, 54, 24, 10, Subtle, false);
            trend = new TrafficTrend { Bounds = new Rectangle(25, 170, 350, 51), BackColor = ClearColor, TabStop = false,
                AccessibleName = "最近 30 秒上传及下载趋势" };
            Controls.Add(trend);
            Put("最近 30 秒", 22, 225, 178, 20, 9, Subtle, false);
            Put("●  下载", 245, 225, 65, 20, 9, Color.FromArgb(190, 203, 249), false);
            Put("●  上传", 314, 225, 64, 20, 9, Good, false);

            modelButton = MakeButton("Codex 模型   查看明细 ›", 22, 246, 354, 22, false);
            modelButton.TextAlign = ContentAlignment.MiddleLeft;
            modelButton.AccessibleName = "查看 Codex 模型路由";
            modelButton.Click += delegate { ShowModelDetails(); };

            listTitle = Put("节点排名", 22, 268, 112, 28, 12, Ink, true);
            allRanksButton = MakeButton("总榜", 136, 269, 48, 28, false);
            allRanksButton.AccessibleName = "查看全部节点排行";
            allRanksButton.Click += delegate
            {
                if (!showHistory) ShowAllRanks();
                else
                {
                    showNetworkHistory = !showNetworkHistory;
                    PaintHistory(latest ?? new Reading());
                }
            };
            historyButton = MakeButton("断线", 187, 269, 80, 28, false);
            historyButton.AccessibleName = "打开断线记录";
            tips.SetToolTip(historyButton, historyButton.AccessibleName);
            historyButton.Click += delegate { ToggleHistory(); };
            rankInfo = Put("", 269, 269, 109, 26, 10, Subtle, false);
            rankInfo.TextAlign = ContentAlignment.MiddleRight;
            for (int i = 0; i < 5; i++)
            {
                int y = 304 + i * 32;
                rankRows[i, 0] = Put("", 22, y, 207, 30, 11, Ink, false);
                rankRows[i, 1] = Put("", 232, y, 49, 30, 10, Ink, false);
                rankRows[i, 2] = Put("", 284, y, 94, 30, 10, Ink, false);
                rankRows[i, 2].TextAlign = ContentAlignment.MiddleRight;
                int row = i;
                incidentButtons[i] = MakeButton("", 111, y, 167, 29, false);
                incidentButtons[i].Visible = false;
                incidentButtons[i].Click += delegate { ShowIncident(row); };
                rankRows[i, 0].Click += delegate { ShowIncident(row); };
                rankRows[i, 2].Click += delegate { ShowIncident(row); };
            }
            progress = Put("等待测速", 22, 489, 242, 31, 10, Subtle, false);
            rankButton = MakeButton("开始测速", 273, 485, 105, 37, true);
            rankButton.Enabled = false;
            rankButton.Click += delegate
            {
                if (probing != null) { probing.Cancel(); return; }
                if (latest != null) StartProbe(latest);
            };

            expanded = Controls.Cast<Control>().ToArray();
            stripLine = Put("待检测", 24, 8, 108, 37, 10.5F, Ink, true);
            stripDown = Put("↓ —", 135, 8, 54, 37, 10F, Ink, true);
            stripUp = Put("↑ —", 192, 8, 54, 37, 10F, Ink, true);
            stripDot = Put("●", 10, 8, 15, 37, 7, Good, true);
            expandButton = MakeButton("⌄", 249, 10, 29, 32, false);
            expandButton.AccessibleName = "展开详情";
            expandButton.Click += delegate { OpenDetails(); };
            strip = Controls.Cast<Control>().Skip(expanded.Length).ToArray();
            foreach (Control control in strip.Where(c => c != expandButton))
            {
                control.Cursor = Cursors.Hand;
                control.MouseDown += StripPressed;
                control.MouseUp += StripReleased;
                control.MouseMove += StripMoved;
            }
            foreach (Control control in strip) control.Hide();

            fullSize = ClientSize;
            stripSize = new Size((int)Math.Round(fullSize.Width * (double)StripWidth / PanelWidth), (int)Math.Round(fullSize.Height * (double)StripHeight / PanelHeight));
            widgetMenu = new ContextMenuStrip();
            widgetMenu.Items.Add("展开 / 收起", null, delegate { if (compact) OpenDetails(); else ToggleCompact(); });
            widgetMenu.Items.Add("最小化到托盘", null, delegate { Hide(); });
            widgetMenu.Items.Add("关闭监测", null, delegate { ExitWidget(); });
            widgetMenu.Items.Add("切换置顶", null, delegate { TogglePin(); });
            ((ToolStripMenuItem)widgetMenu.Items[3]).Checked = TopMost;
            widgetMenu.Items.Add("移到屏幕右上角", null, delegate { MoveToCorner(); });
            widgetMenu.Items.Add("查看全部节点排行", null, delegate { ShowAllRanks(); });
            widgetMenu.Items.Add("近期断线记录", null, delegate { if (compact) OpenDetails(); if (!showHistory) ToggleHistory(); });
            widgetMenu.Items.Add("Codex 模型路由", null, delegate { ShowModelDetails(); });
            var flow = new ToolStripMenuItem("流量视图");
            foreach (var option in new[] { TrafficView.Automatic, TrafficView.Direct, TrafficView.Clash })
            {
                var selectedView = option;
                var item = new ToolStripMenuItem(option == TrafficView.Automatic ? "自动" : option == TrafficView.Direct ? "Codex 直连" : "Clash 转发");
                item.Checked = option == trafficView;
                item.Click += delegate
                {
                    trafficView = selectedView;
                    foreach (ToolStripMenuItem choice in flow.DropDownItems) choice.Checked = choice == item;
                    if (latest != null)
                    {
                        PushTrend(latest);
                        RefreshView(latest, DateTime.UtcNow);
                    }
                };
                flow.DropDownItems.Add(item);
            }
            widgetMenu.Items.Add(flow);
            glass.ShowMenu = delegate { Activate(); widgetMenu.Show(Cursor.Position); };
            glass.StartDrag = BeginDrag;
            glass.CompactClick = OpenDetails;
            ContextMenuStrip = widgetMenu;
            foreach (Control child in Controls) child.ContextMenuStrip = widgetMenu;
            KeyPreview = true;

            motionTimer = new System.Windows.Forms.Timer { Interval = 16 };
            motionTimer.Tick += delegate { AdvanceRankMotion(); };
            if (!preview) ToggleCompact();

            if (preview)
            {
                summary.Text = "正在转发";
                statusDot.ForeColor = Good;
                actual.Text = "美国 Y02";
                evidence.Text = "16 条连接";
                ShowRate(downValue, downUnit, 18200, true);
                ShowRate(upValue, upUnit, 1400, true);
                for (int i = 0; i < 30; i++)
                    trend.Add(900 + (Math.Sin(i * 0.6) + 1) * 1600, 3800 + Math.Abs(Math.Sin(i * 0.47)) * 15000 + (i % 8 == 4 ? 4700 : 0));
                rankInfo.Text = "长测剩余 03:46";
                progress.Text = "长测中 · 5 条线路";
                rankButton.Text = "停止测速";
                rankButton.Enabled = true;
                Row(0, "1    美国 Y02", "6/6", "在线", true);
                Row(1, "2    英国 Y01", "6/6", "在线", false);
                Row(2, "3    澳大利亚 Y01", "6/6", "在线", false);
                Row(3, "4    日本 Y10", "5/6", "重连 1 次", false);
                Row(4, "5    日本 Y09", "4/6", "响应超时", false);
                stripLine.Text = "美国 Y02";
                stripDown.Text = "↓ 18.2K";
                stripUp.Text = "↑ 1.4K";
                return;
            }

            hoverTimer = new System.Windows.Forms.Timer { Interval = 80 };
            hoverTimer.Tick += delegate { TrackPointer(); };
            glass.PointerMoved = TrackPointer;
            foreach (Control child in Controls) child.MouseMove += delegate { TrackPointer(); };
            VisibleChanged += delegate
            {
                SetHover(false);
                if (Visible) { AlignGlass(); hoverTimer.Start(); }
                else { hoverTimer.Stop(); glass.Hide(); }
            };
            LocationChanged += delegate { AlignGlass(); };
            SizeChanged += delegate { AlignGlass(); };

            monitor = new LocalMonitor();
            ranker = new Ranker(monitor.Clash);
            lastRank = RankingStore.Read();
            trayIcon = CreateTrayIcon();
            Icon = trayIcon;
            trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("显示悬浮窗", null, delegate { ShowWidget(); });
            trayMenu.Items.Add("移到屏幕右上角", null, delegate { MoveToCorner(); ShowWidget(); });
            trayMenu.Items.Add("切换置顶", null, delegate { TogglePin(); });
            trayMenu.Items.Add("退出监测", null, delegate { ExitWidget(); });
            tray = new NotifyIcon { Icon = trayIcon, Text = "OpenAI 转发", Visible = true, ContextMenuStrip = trayMenu };
            tray.DoubleClick += delegate { ShowWidget(); };
            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += async delegate { await Poll(); };
            Shown += async delegate { await BeginMonitoring(); };
        }

        public async Task BeginMonitoring()
        {
            if (preview || timer.Enabled) return;
            fullSize = new Size((int)Math.Round(PanelWidth * ClientSize.Width / (double)StripWidth), (int)Math.Round(PanelHeight * ClientSize.Height / (double)StripHeight));
            stripSize = ClientSize;
            MoveToCorner();
            timer.Start();
            await Poll();
        }

        private async Task Poll()
        {
            if (reading || exiting) return;
            reading = true;
            try
            {
                var next = await Task.Run(() => monitor.Read(lifetime.Token), lifetime.Token);
                var rankWrite = RankingStore.LastWriteUtc;
                if (rankWrite != lastRankingWrite)
                {
                    var stored = RankingStore.Read();
                    if (stored != null && (lastRank == null || stored.FinishedUtc > lastRank.FinishedUtc))
                    {
                        lastRank = stored;
                        UpdateRankingDetails();
                    }
                    lastRankingWrite = rankWrite;
                }
                var now = DateTime.UtcNow;
                latest = next;
                clashRates.Update(next.Connections, next.CanReadConnections, true, now);
                directRates.Update(next.DirectConnections, next.CanReadDirect, false, now);
                PushTrend(next);
                if (next.Faults.Length > 0) lastFault = next.Faults.Max();
                RefreshView(next, now);
                if (timeoutGate.ShouldRank(now, next.Roster, next.Internet, probing != null, next.NodeFaults)) StartProbe(next);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { summary.Text = "本机监测暂未读取成功"; statusDot.ForeColor = Warning; }
            finally { reading = false; }
        }

        private async void StartProbe(Reading reading)
        {
            if (probing != null || exiting || (reading.Roster == null && !reading.CanProbeDirect)) return;
            var roster = reading.Roster;
            var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            probing = run;
            rankButton.Enabled = true;
            rankButton.Text = "停止测速";
            progress.Text = "正在测速";
            try
            {
                var updates = new Progress<ProbeProgress>(s =>
                {
                    if (exiting || probing != run || run.IsCancellationRequested) return;
                    running = s;
                    if (s.IsScreening)
                    {
                        currentScreen = s;
                        UpdateRankingDetails();
                    }
                    if (latest != null) RefreshView(latest, DateTime.UtcNow);
                });
                var result = await ranker.Run(roster, updates, run.Token, includeDirect: reading.CanProbeDirect);
                lastRank = result;
                string message = "已测 " + result.Screened + " 条线路" + (result.Scores.Any(s => s.IsDirect) ? " · 含直连" : "");
                if (result.Recommended == null) message += " · 暂无推荐";
                try { await Task.Run(() => RankingStore.Save(result), run.Token); }
                catch (IOException) { message = "本轮结果只保留在窗口中"; }
                catch (UnauthorizedAccessException) { message = "本轮结果只保留在窗口中"; }
                progress.Text = message;
            }
            catch (OperationCanceledException) { if (!exiting) progress.Text = "本轮测速已停止"; }
            catch (Exception error) { if (!exiting) progress.Text = error is IOException ? error.Message : "Clash 暂未返回测速结果"; }
            finally
            {
                probing = null;
                running = null;
                currentScreen = null;
                UpdateRankingDetails();
                run.Dispose();
                if (closeAfterProbe) { closeAfterProbe = false; ExitWidget(); }
                else if (!exiting)
                {
                    rankButton.Text = "开始测速";
                    if (latest != null) RefreshView(latest, DateTime.UtcNow);
                }
            }
        }

        private bool ShowsDirect(Reading current)
        {
            return trafficView == TrafficView.Direct || (trafficView == TrafficView.Automatic && current.CanReadDirect);
        }

        private void PushTrend(Reading current)
        {
            bool direct = ShowsDirect(current);
            if (trendIsDirect != direct) trend.Clear();
            trendIsDirect = direct;
            var rates = direct ? directRates : clashRates;
            trend.Add(rates.Known ? rates.Up : double.NaN, rates.Known ? rates.Down : double.NaN);
        }

        private void RefreshView(Reading current, DateTime now)
        {
            bool direct = ShowsDirect(current);
            var rates = direct ? directRates : clashRates;
            var lastTraffic = rates.Recent;
            var reportedFault = direct ? (current.RecentCodexFault == null ? DateTime.MinValue : current.RecentCodexFault.At) : lastFault;
            var visible = direct ? current.DirectConnections : current.Connections;
            bool available = direct ? current.CanReadDirect : current.CanReadConnections;
            bool recentTraffic = (now - lastTraffic).TotalSeconds < 3;
            bool fault = (now - reportedFault).TotalSeconds < 60 && reportedFault > lastTraffic;
            if (current.Internet == false) SetStatus("网络中断", Warning);
            else if (!direct && current.Roster == null) SetStatus("Clash 不可用", Warning);
            else if (fault) SetStatus("连接有错误", Warning);
            else if (!available) SetStatus(direct ? "直连路径未确认" : "连接数据暂不可读", Warning);
            else if (direct && visible.Length > 0 && !rates.Known) SetStatus("已连接 · 速率待取样", Accent);
            else if (recentTraffic) SetStatus(direct ? "直连有流量" : "正在转发", Good);
            else if (visible.Length > 0) SetStatus("连接空闲", Accent);
            else SetStatus("暂无流量", Subtle);

            var routes = current.Connections.Select(c => c.Route).Where(route => route.Length > 0).Distinct().ToArray();
            string selected = current.Roster == null ? "" : Display(current.Roster.Selected);
            actual.Text = direct ? "Codex 本机直连" : routes.Length == 0 ? (selected.Length == 0 ? "未观测到线路" : ShortNode(selected, 33))
                : routes.Length == 1 ? ShortNode(routes[0], 33) : "多条线路";
            string details = routes.Length > 0 ? string.Join(Environment.NewLine, routes.Select(Display)) : "";
            if (selected.Length > 0) details += (details.Length == 0 ? "" : Environment.NewLine) + "Clash 当前选择  " + selected;
            if (current.CanReadDirect) details += Environment.NewLine + "Codex 直连 TCP " + current.DirectConnections.Length + " 条";
            if (current.CanReadConnections) details += Environment.NewLine + "Clash 转发 " + current.Connections.Length + " 条";
            if (direct && available && rates.Counted < visible.Length)
                details += Environment.NewLine + "速率覆盖 " + rates.Counted + "/" + visible.Length + " 条 TCP 连接";
            tips.SetToolTip(actual, details);
            var lastNodeFault = current.RecentClashNodeFault;
            var localFault = direct ? current.RecentCodexFault : current.RecentLocalFault;
            bool nodeError = !direct && lastNodeFault != null && now - lastNodeFault.At < TimeSpan.FromSeconds(60) && lastNodeFault.At > lastTraffic;
            bool localError = localFault != null && now - localFault.At < TimeSpan.FromSeconds(45) && localFault.At > lastTraffic;
            evidence.Text = nodeError ? lastNodeFault.Description : localError ? localFault.Description :
                available ? visible.Length + " 条连接" + (direct && rates.Counted > 0 && rates.Counted < visible.Length ? " · " + rates.Counted + " 条计速" : "") : "";
            evidence.ForeColor = nodeError || localError ? Warning : Subtle;
            string timestamp = reportedFault > lastTraffic ? "最近错误 " + Clock(reportedFault) : "最近收发 " + Clock(lastTraffic);
            string lastIncident = lastNodeFault == null ? "" : Environment.NewLine + "所选节点最近记录  " + Clock(lastNodeFault.At) + "  " + lastNodeFault.Description;
            tips.SetToolTip(evidence, timestamp + lastIncident + (current.CanReadCodex ? "" : " · Codex 日志暂不可读"));
            string modelLine = UpdateModelSummary(current);
            tips.SetToolTip(stripLine, details + Environment.NewLine + summary.Text + lastIncident + Environment.NewLine + modelLine);

            ShowRate(downValue, downUnit, rates.Down, rates.Known);
            ShowRate(upValue, upUnit, rates.Up, rates.Known);
            stripLine.Text = nodeError ? (lastNodeFault.TimedOut ? "节点超时" : "节点断线") : localError ? localFault.Description : statusDot.ForeColor == Warning ? summary.Text :
                direct ? "直连 · " + visible.Length + " 条" : routes.Length == 0 ? "暂无流量" : routes.Length == 1 ? ShortNode(routes[0], 12) : "多条线路";
            stripDown.Text = rates.Known ? "↓ " + CompactRate(rates.Down) : "↓ —";
            stripUp.Text = rates.Known ? "↑ " + CompactRate(rates.Up) : "↑ —";
            stripDot.ForeColor = nodeError || localError ? Warning : statusDot.ForeColor;
            if (probing == null) rankButton.Enabled = current.Roster != null || current.CanProbeDirect;

            if (showHistory) { PaintHistory(current); return; }

            Ranking shown = lastRank;
            if (running != null)
            {
                bool isLong = running.EndsUtc != DateTime.MinValue;
                listTitle.Text = running.IsScreening ? "初测排名" : isLong ? "长测排名" : "节点排名";
                rankInfo.Text = running.IsScreening ? "通过 " + running.PassedScreen + " 条" :
                    isLong ? "长测剩余 " + Countdown(now, running.EndsUtc) : "临时排名";
                progress.Text = running.Stage;
                var scores = running.IsScreening ? running.Scores.Where(s => s.Screening > 0).Take(5).ToArray() : running.Scores;
                PaintRanks(scores, isLong, null, running.IsScreening);
                return;
            }
            listTitle.Text = "节点排名";
            rankInfo.Text = shown == null ? "" : Clock(shown.FinishedUtc) + ((now - shown.FinishedUtc).TotalMinutes > 15 ? " · 历史结果" : " 完成");
            string recommendation = shown == null || (now - shown.FinishedUtc).TotalMinutes > 15 ? null : shown.Recommended;
            if (recommendation != null && lastNodeFault != null && lastNodeFault.At > shown.FinishedUtc && current.Roster != null &&
                recommendation == current.Roster.ProfileId + "|" + lastNodeFault.Node)
                recommendation = null;
            PaintRanks(shown == null ? null : shown.Scores.Where(s => s.LongCount > 0).ToArray(), true,
                recommendation);
        }

        private void ToggleHistory()
        {
            showHistory = !showHistory;
            FinishRankMotion();
            listTitle.Text = showHistory ? "对话断线" : "节点排名";
            historyButton.Text = showHistory ? "返回" : "断线";
            historyButton.AccessibleName = showHistory ? "返回节点排名" : "打开断线记录";
            tips.SetToolTip(historyButton, historyButton.AccessibleName);
            if (!showHistory)
            {
                allRanksButton.Text = "总榜";
                allRanksButton.AccessibleName = "查看全部节点排行";
                tips.SetToolTip(allRanksButton, "");
            }
            for (int i = 0; i < 5; i++)
            {
                rankRows[i, 0].Width = (showHistory ? 88 : 207) * fullSize.Width / PanelWidth;
                rankRows[i, 0].Cursor = showHistory ? Cursors.Hand : Cursors.Default;
                rankRows[i, 2].Cursor = showHistory ? Cursors.Hand : Cursors.Default;
            }
            RefreshIncidentButtons();
            if (latest != null) RefreshView(latest, DateTime.UtcNow);
            else if (showHistory) PaintHistory(new Reading());
        }

        public void ShowHistoryPreview()
        {
            var reply = NodeFault.FromCodex(DateTime.UtcNow.AddMinutes(-2), "stream disconnected before completion: error decoding response body");
            reply.ConversationTitle = "主控示例";
            var send = NodeFault.FromCodex(DateTime.UtcNow.AddMinutes(-3), "error sending request for https://chatgpt.com/backend-api/codex/responses: os error 10053");
            send.ConversationTitle = "工作流测试";
            var outage = NodeFault.FromForwarder(DateTimeOffset.Now.AddMinutes(-7).ToString("o") + " WAITING_FOR_CLASH_DIRECT Local SOCKS connect timed out");
            outage.RecoveredAt = outage.At.AddSeconds(7.2);
            latest = new Reading {
                Roster = new ProxyRoster { Selected = "美国 Y02" },
                CodexIncidents = new[] { reply, send },
                NetworkIncidents = new[] { outage },
                CanReadConnections = true
            };
            if (!showHistory) ToggleHistory();
            else PaintHistory(latest);
        }

        private void PaintHistory(Reading current)
        {
            listTitle.Text = showNetworkHistory ? "网络异常" : "对话断线";
            allRanksButton.Text = showNetworkHistory ? "对话" : "网络";
            allRanksButton.AccessibleName = showNetworkHistory ? "查看 Codex 对话断线" : "查看本机与 Clash 网络异常";
            tips.SetToolTip(allRanksButton, allRanksButton.AccessibleName);
            rankInfo.Text = "最近 5 条";
            displayedIncidents = showNetworkHistory ? current.NetworkIncidents : current.CodexIncidents;
            RefreshIncidentButtons();
            for (int i = 0; i < 5; i++)
            {
                var item = displayedIncidents.ElementAtOrDefault(i);
                Row(i, item == null ? (i == 0 ? "暂无记录" : "") : item.At.ToLocalTime().ToString("HH:mm:ss"),
                    "", item == null ? "" : item.Status, false);
            }
        }

        private void RefreshIncidentButtons()
        {
            for (int i = 0; i < incidentButtons.Length; i++)
            {
                var item = showHistory ? displayedIncidents.ElementAtOrDefault(i) : null;
                rankRows[i, 1].Visible = !compact && !showHistory;
                var button = incidentButtons[i];
                button.Visible = !compact && item != null;
                if (item == null) continue;
                string label = "查看明细 · " + item.HistoryTitle + " · " + item.Status;
                button.Text = item.HistoryTitle;
                button.AccessibleName = label;
                tips.SetToolTip(button, label);
                tips.SetToolTip(rankRows[i, 0], label);
                tips.SetToolTip(rankRows[i, 2], label);
            }
        }

        private string UpdateModelSummary(Reading current)
        {
            var focus = current.ModelRoutes.FirstOrDefault(route => !route.Ended) ?? current.ModelRoutes.FirstOrDefault();
            string caption = focus == null ? (current.CanReadModelRoutes ? "暂无近期请求" : "读取中") :
                focus.CapacityRetry && !focus.Ended ? "容量重试 · " + (focus.Requested ?? focus.Selected ?? "") :
                focus.Reported != null ? ShortNode(focus.Reported, 19) + (focus.Changed ? " · 与请求不同" : " · 服务端") :
                focus.ResponseBodyModel != null ? ShortNode(focus.ResponseBodyModel, 19) + " · 响应体标签" :
                focus.LastResponseBodyModel != null ? ShortNode(focus.LastResponseBodyModel, 19) + " · 最近回复" :
                focus.Requested != null ? ShortNode(focus.Requested, 19) + " · 路由无记录" : "路由无记录";
            modelButton.Text = "模型  " + caption + "  ›";
            modelButton.ForeColor = focus != null && (focus.CapacityRetry && !focus.Ended || focus.Changed) ? Warning : Ink;
            tips.SetToolTip(modelButton, focus == null ? caption : focus.Title + " · " + focus.State + Environment.NewLine + caption);
            if (modelDetails != null && !modelDetails.IsDisposed && modelDetails.Visible) modelDetails.UpdateRoutes(current.CanReadModelRoutes, current.ModelRoutes, current.LastModelProbe, current.DesktopModelCaptureActive);
            return "模型 · " + caption;
        }

        private void ShowModelDetails()
        {
            if (modelDetails == null || modelDetails.IsDisposed) modelDetails = new ModelRouteDetails();
            var reading = latest ?? new Reading();
            modelDetails.UpdateRoutes(reading.CanReadModelRoutes, reading.ModelRoutes, reading.LastModelProbe, reading.DesktopModelCaptureActive);
            if (modelDetails.Visible) modelDetails.Activate();
            else if (!preview) modelDetails.Show(this);
        }

        private void ShowIncident(int row)
        {
            var item = showHistory ? displayedIncidents.ElementAtOrDefault(row) : null;
            if (item == null) return;
            if (incidentDetails == null || incidentDetails.IsDisposed)
                incidentDetails = new IncidentDetails();
            incidentDetails.SetIncident(item);
            if (incidentDetails.Visible) incidentDetails.Activate();
            else if (!preview) incidentDetails.Show(this);
        }

        private void PaintRanks(NodeScore[] scores, bool longTest, string recommended, bool initial = false)
        {
            var upcoming = new string[5];
            bool reorder = false;
            for (int i = 0; i < 5; i++)
            {
                if (scores == null || i >= scores.Length)
                {
                    var empty = initial ? "暂无通过初测的节点" : probing == null ? "暂无测速结果" : "";
                    Row(i, i == 0 ? empty : "", "", "", false);
                    continue;
                }
                var score = scores[i];
                upcoming[i] = score.Key;
                bool pick = score.Key == recommended;
                string node = (i + 1) + "    " + ShortNode(score.Node, pick ? 17 : 20) + (pick ? "  推荐" : "");
                string count = initial ? "" : longTest ? score.LongPassed + "/" + score.LongCount : score.Passed + "/6";
                int worst = longTest ? score.LongWorst : score.Worst;
                string status = longTest && running != null ? (score.LinkState == "在线" ? "入口有响应" : score.LinkState) :
                    worst > 0 ? (worst / 1000.0).ToString("0.0") + " 秒" : "—";
                if (longTest && running != null && score.Connections > 1 && score.LinkState == "在线") status = "重连 " + (score.Connections - 1) + " 次";
                Row(i, node, count, initial ? score.Screening + " ms" : status, pick);
                tips.SetToolTip(rankRows[i, 0], string.IsNullOrEmpty(score.Subscription) ? score.Node : score.Subscription + " · " + score.Node);
            }
            if (running != null && longTest && !compact && Visible && SystemInformation.IsMenuAnimationEnabled && !SystemInformation.HighContrast &&
                !upcoming.SequenceEqual(previousRanks))
            {
                FinishRankMotion();
                rowStart = rankRows[0, 0].Top;
                rowHeight = rankRows[1, 0].Top - rowStart;
                for (int i = 0; i < 5; i++)
                {
                    int oldIndex = upcoming[i] == null ? -1 : Array.IndexOf(previousRanks, upcoming[i]);
                    rankOffset[i] = oldIndex < 0 ? 0 : Math.Max(-8, Math.Min(8, (oldIndex - i) * 8));
                    reorder |= rankOffset[i] != 0;
                }
                if (reorder)
                {
                    motionStarted = DateTime.UtcNow;
                    motionFrame = -1;
                    motionTimer.Start();
                    AdvanceRankMotion();
                }
            }
            Array.Copy(upcoming, previousRanks, 5);
        }

        private void ShowAllRanks()
        {
            if (rankingDetails == null || rankingDetails.IsDisposed)
            {
                rankingDetails = new RankingDetails(currentScreen != null);
                UpdateRankingDetails();
                rankingDetails.Show(this);
            }
            else rankingDetails.Activate();
        }

        private void UpdateRankingDetails()
        {
            if (rankingDetails != null && !rankingDetails.IsDisposed)
                rankingDetails.SetResults(lastRank, currentScreen);
        }

        private void AdvanceRankMotion()
        {
            double remaining = Math.Max(0, 1 - (DateTime.UtcNow - motionStarted).TotalMilliseconds / 145.0);
            int frame = (int)Math.Ceiling(remaining * 10);
            if (frame != motionFrame || remaining == 0)
            {
                motionFrame = frame;
                for (int row = 0; row < 5; row++)
                {
                    for (int col = 0; col < 3; col++)
                        rankRows[row, col].Top = rowStart + row * rowHeight + (int)Math.Round(rankOffset[row] * remaining * remaining);
                    if (remaining == 0) rankOffset[row] = 0;
                }
            }
            if (remaining == 0) motionTimer.Stop();
        }

        private void FinishRankMotion()
        {
            if (!motionTimer.Enabled) return;
            motionStarted = DateTime.MinValue;
            AdvanceRankMotion();
        }

        private void Row(int i, string node, string passed, string state, bool pick)
        {
            string[] values = { node, passed, state ?? "" };
            for (int col = 0; col < values.Length; col++)
            {
                var label = rankRows[i, col];
                if (label.Text != values[col]) label.Text = values[col];
                label.ForeColor = col == 2 && values[col].Contains("超时") ? Warning : pick && col == 0 ? Good : col > 0 ? Subtle : Ink;
            }
        }

        private static string Countdown(DateTime now, DateTime end)
        {
            return TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling((end - now).TotalSeconds))).ToString(@"mm\:ss");
        }

        private static void ShowRate(Label value, Label unit, double rate, bool available)
        {
            value.Text = available ? RateValue(rate) : "—";
            unit.Text = available ? (rate >= 1000000 ? "MB/s" : "KB/s") : "";
        }

        private static string RateValue(double rate)
        {
            double value = rate / (rate >= 1000000 ? 1000000 : 1000);
            return value.ToString(value >= 100 ? "0" : "0.#");
        }

        private static string CompactRate(double input) { return RateValue(input) + (input >= 1000000 ? "M" : "K"); }
        private static string ShortNode(string value, int length) { value = Display(value).Split('|')[0].Trim(); return value.Length > length ? value.Substring(0, length - 1) + "…" : value; }
        private static string Clock(DateTime value) { return value == DateTime.MinValue ? "—" : value.ToLocalTime().ToString("HH:mm:ss"); }
        private static string Display(string value) { return string.IsNullOrWhiteSpace(value) ? "—" : Regex.Replace(value, @"^(?:\uD83C[\uDDE6-\uDDFF]){2}\s*", ""); }
        private void SetStatus(string text, Color color)
        {
            summary.Text = text;
            statusDot.ForeColor = color;
            if (tray != null) tray.Text = "OpenAI 转发 · " + text;
        }
        private void TogglePin() { TopMost = !TopMost; ((ToolStripMenuItem)widgetMenu.Items[3]).Checked = TopMost; AlignGlass(); }
        public void ShowWidget() { if (exiting) return; if (!Visible) Show(); BringToFront(); Activate(); AlignGlass(true); }
        private void MoveToCorner() { var area = Screen.FromControl(this).WorkingArea; Location = new Point(area.Right - Width - 18, area.Top + 32); }

        public void SetHover(bool hover)
        {
            hovering = hover;
            ((OverlayButton)expandButton).Reveal = hover;
            expandButton.Invalidate();
        }

        private void TrackPointer()
        {
            if (exiting || !Visible) return;
            bool inside = Bounds.Contains(Cursor.Position);
            if (inside != hovering) SetHover(inside);
            if (glass.UpdatePointer(this, inside)) AlignGlass();
            // Mouse events wake the effect immediately. The fast timer is only for easing between events.
            int interval = glass.IsSettling ? 16 : 80;
            if (hoverTimer.Interval != interval) hoverTimer.Interval = interval;
        }

        private void OpenDetails()
        {
            if (!compact || exiting) return;
            ToggleCompact();
            if (!preview) Activate();
        }

        private void AlignGlass(bool restack = false)
        {
            if (preview || exiting || !IsHandleCreated) return;
            try { glass.Align(this, compact, restack); }
            catch (System.ComponentModel.Win32Exception) { glass.Hide(); }
        }

        public void ToggleCompact()
        {
            var area = Screen.FromControl(this).WorkingArea;
            var right = Right;
            compact = !compact;
            SuspendLayout();
            foreach (Control control in expanded) control.Visible = !compact;
            foreach (Control control in strip) control.Visible = compact;
            RefreshIncidentButtons();
            ClientSize = compact ? stripSize : fullSize;
            if (IsHandleCreated && !preview)
                Location = new Point(Math.Max(area.Left, Math.Min(area.Right - Width, right - Width)),
                    Math.Max(area.Top, Math.Min(area.Bottom - Height, Top)));
            ResumeLayout(false);
            if (compact && Visible && ContainsFocus) expandButton.Focus();
            if (compact) FinishRankMotion();
            AlignGlass();
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (keyData == Keys.Escape && !compact)
            {
                ToggleCompact();
                return true;
            }
            return base.ProcessCmdKey(ref message, keyData);
        }

        public object ValidateUi()
        {
            if (TransparencyKey != ClearColor || AutoScaleMode != AutoScaleMode.Dpi ||
                !rankButton.Visible || downValue.Font.SizeInPoints < 20 || !trend.Visible) throw new InvalidOperationException("expanded overlay");
            using (var normal = GlassBackdrop.Render(ClientSize, false))
            {
                var pane = normal.GetPixel(normal.Width / 2, normal.Height / 3);
                if ((!SystemInformation.HighContrast && (pane.A <= 100 || pane.A >= 245)) || normal.GetPixel(0, 0).A != 0)
                    throw new InvalidOperationException("translucent glass");
            }
            var trail = new RippleTrail();
            trail.Advance(new PointF(75, 20), true, .02, 1);
            if (trail.Active) throw new InvalidOperationException("hover alone makes no ripple");
            trail.Advance(new PointF(123, 20), true, .04, 1);
            trail.Advance(new PointF(123, 44), true, .02, 1);
            if (trail.Count != 4 || trail[0].Center != new PointF(91, 20) || trail[3].Center != new PointF(123, 36) ||
                trail[0].Progress <= trail[3].Progress)
                throw new InvalidOperationException("ripple origins follow the actual cursor path");
            var first = trail[0];
            trail.Advance(new PointF(123, 44), true, .05, 1);
            if (trail.Count != 4 || trail[0].Center != first.Center || trail[0].Age <= first.Age)
                throw new InvalidOperationException("motion stops spawning ripples and existing origins stay fixed");
            using (var idleGlass = GlassBackdrop.Render(new Size(StripWidth, StripHeight), true))
            using (var activeGlass = GlassBackdrop.Render(idleGlass.Size, true))
            {
                new GlassRefraction(idleGlass, true).Apply(activeGlass, trail);
                bool interiorChanged = false;
                for (int y = 10; y <= 39 && !interiorChanged; y++)
                    for (int x = 75; x <= 137 && !interiorChanged; x++)
                        interiorChanged = activeGlass.GetPixel(x, y) != idleGlass.GetPixel(x, y);
                if (!interiorChanged || activeGlass.GetPixel(160, 2) != idleGlass.GetPixel(160, 2) ||
                    activeGlass.GetPixel(240, 25) != idleGlass.GetPixel(240, 25) ||
                    activeGlass.GetPixel(107, 24).A != idleGlass.GetPixel(107, 24).A)
                    throw new InvalidOperationException("ripples affect the pointer path inside the glass");
            }
            trail.Advance(new PointF(400, 100), false, RippleTrail.Lifetime, 1);
            if (trail.Active) throw new InvalidOperationException("ripples fade completely");
            trail.Advance(new PointF(320, 35), true, .016, 1);
            if (trail.Active) throw new InvalidOperationException("no line is drawn from an off-window cursor");
            trail.Advance(new PointF(10, 35), true, .016, 1);
            if (trail.Count < 3 || trail.Count > 7 || trail[0].Center.X - 10 > RippleTrail.Length)
                throw new InvalidOperationException("fast sweeps retain a short trail");
            var reflection = new EdgeReflection();
            reflection.Advance(new PointF(196, 4), true, .08);
            using (var baseGlass = GlassBackdrop.Render(new Size(StripWidth, StripHeight), true))
            using (var litGlass = GlassBackdrop.Render(baseGlass.Size, true))
            {
                using (var context = Graphics.FromImage(litGlass)) GlassBackdrop.PaintReflection(context, litGlass.Size, true, reflection);
                if (litGlass.GetPixel(196, 2) == baseGlass.GetPixel(196, 2) || litGlass.GetPixel(196, 26) != baseGlass.GetPixel(196, 26))
                    throw new InvalidOperationException("edge reflection stays separate from the pointer trail");
            }
            for (int i = 0; i < 10; i++) reflection.Advance(PointF.Empty, false, .05);
            if (reflection.Strength != 0 || reflection.IsSettling) throw new InvalidOperationException("reflection fades when leaving");
            glass.Align(this, false);
            glass.Hide();
            hideButton.PerformClick();
            if (!Visible || !stripLine.Visible || rankButton.Visible || ClientSize != stripSize || ClientSize.Width >= fullSize.Width)
                throw new InvalidOperationException("compact overlay stays visible");
            SetHover(true);
            if (!((OverlayButton)expandButton).Reveal) throw new InvalidOperationException("hover reveals expand affordance");
            expandButton.PerformClick();
            if (!Visible || stripLine.Visible || !rankButton.Visible || ClientSize.Height != fullSize.Height)
                throw new InvalidOperationException("expand restores controls");
            UpdateModelSummary(new Reading { CanReadModelRoutes = true, ModelRoutes = new[] {
                new ModelRoute { Requested = "gpt-6.2-astra", Title = "主控示例", Running = true } } });
            if (!modelButton.Visible || modelButton.Bottom > listTitle.Top || !modelButton.Text.Contains("路由无记录") ||
                TextRenderer.MeasureText(modelButton.Text, modelButton.Font).Width > modelButton.Width - 20)
                throw new InvalidOperationException("model evidence fits the expanded panel");
            var key = new Message();
            if (!ProcessCmdKey(ref key, Keys.Escape) || ClientSize != stripSize) throw new InvalidOperationException("Escape collapses the popup");
            OpenDetails();
            ShowHistoryPreview();
            if (listTitle.Text != "对话断线" || rankRows[0, 2].Text != "回复断开")
                throw new InvalidOperationException("conversation history can be opened");
            if (incidentButtons[0].Text != "主控示例" || rankRows[1, 2].Text != "发送失败" || incidentButtons[1].Right > rankRows[1, 2].Left)
                throw new InvalidOperationException("history displays the conversation and error in the narrow panel");
            incidentButtons[0].PerformClick();
            if (incidentDetails == null || !incidentDetails.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TextBox>()
                .Any(field => field.AccessibleName == "对话" && field.Text == "主控示例") ||
                !incidentDetails.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TextBox>()
                    .Any(field => field.AccessibleName == "出错环节" && field.Text == "Codex 读取回复"))
                throw new InvalidOperationException("the history row opens its own details");
            allRanksButton.PerformClick();
            if (listTitle.Text != "网络异常" || rankRows[0, 2].Text != "端口超时" || incidentButtons[1].Visible)
                throw new InvalidOperationException("the proxy record is shown only in network history");
            incidentButtons[0].PerformClick();
            if (!incidentDetails.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TextBox>()
                .Any(field => field.AccessibleName == "日志与恢复" && field.Text.Contains("7.2 秒后")))
                throw new InvalidOperationException("network history shows its recorded recovery time");
            incidentDetails.Dispose();
            historyButton.PerformClick();
            if (listTitle.Text != "节点排名") throw new InvalidOperationException("history can return to ranking");
            widgetMenu.Items[1].PerformClick();
            if (Visible) throw new InvalidOperationException("minimize hides the overlay");
            Show();
            widgetMenu.Items[2].PerformClick();
            if (!IsDisposed) throw new InvalidOperationException("close disposes the overlay");
            return new { passed = 14, transparency = true, hover = true, ripplePath = true, refraction = true, fadesOnStop = true,
                shortWake = true, edgeReflection = true, compact = true, expand = true, escape = true, history = true, historyDetails = true, minimize = true, close = true };
        }

        public void ExitWidget()
        {
            if (probing != null) { closeAfterProbe = true; probing.Cancel(); Hide(); return; }
            exiting = true;
            Close();
        }

        private Label Put(string value, int x, int y, int width, int height, float size, Color color, bool bold) { return At(this, value, x, y, width, height, size, color, bold); }

        private static Label At(Control parent, string value, int x, int y, int width, int height, float size, Color color, bool bold)
        {
            var text = new OutlinedLabel {
                Text = value, Bounds = new Rectangle(x, y, width, height), AutoEllipsis = true,
                Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
                TextAlign = ContentAlignment.MiddleLeft, ForeColor = color, BackColor = ClearColor
            };
            parent.Controls.Add(text);
            return text;
        }

        private Button MakeButton(string value, int x, int y, int width, int height, bool primary)
        {
            var b = new OverlayButton(primary) {
                Text = value, Bounds = new Rectangle(x, y, width, height), BackColor = ClearColor, ForeColor = Ink,
                FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false, Cursor = Cursors.Hand,
                Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold), Reveal = value != "⌄"
            };
            Controls.Add(b);
            return b;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!preview && !exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                BeginInvoke(new Action(ExitWidget));
                return;
            }
            exiting = true;
            if (modelDetails != null) modelDetails.Dispose();
            if (timer != null) { timer.Stop(); timer.Dispose(); }
            if (hoverTimer != null) { hoverTimer.Stop(); hoverTimer.Dispose(); }
            if (motionTimer != null) { motionTimer.Stop(); motionTimer.Dispose(); }
            glass.Dispose();
            lifetime.Cancel();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            if (trayIcon != null) trayIcon.Dispose();
            if (trayMenu != null) trayMenu.Dispose();
            if (widgetMenu != null) widgetMenu.Dispose();
            tips.Dispose();
            base.OnFormClosing(e);
        }

        private sealed class OutlinedLabel : Label
        {
            protected override void OnPaint(PaintEventArgs e)
            {
                if (string.IsNullOrEmpty(Text)) return;
                var bounds = Rectangle.Inflate(ClientRectangle, -3, -1);
                using (var path = new GraphicsPath())
                using (var format = new StringFormat {
                    Alignment = TextAlign == ContentAlignment.MiddleRight ? StringAlignment.Far : StringAlignment.Near,
                    LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
                    Trimming = StringTrimming.EllipsisCharacter
                })
                using (var halo = new Pen(Color.FromArgb(25, 29, 36), Math.Max(1.5f, e.Graphics.DpiX / 60f)) { LineJoin = LineJoin.Round })
                using (var fill = new SolidBrush(ForeColor))
                {
                    path.AddString(Text, Font.FontFamily, (int)Font.Style, Font.SizeInPoints * e.Graphics.DpiY / 72f, bounds, format);
                    // Keep the outer halo free of color-key fringes, and smooth the fill inside it.
                    e.Graphics.SmoothingMode = SmoothingMode.None;
                    e.Graphics.DrawPath(halo, path);
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    e.Graphics.FillPath(fill, path);
                }
            }
        }

        private sealed class OverlayButton : Button
        {
            private readonly bool primary;
            private bool over, down;
            public bool Reveal { get; set; }

            public OverlayButton(bool emphasis) { primary = emphasis; SetStyle(ControlStyles.OptimizedDoubleBuffer, true); }

            protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { over = false; down = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { down = e.Button == MouseButtons.Left; Invalidate(); base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(ClearColor);
                if (!Reveal && !over && !(Focused && ShowFocusCues)) return;
                var rect = Rectangle.Inflate(ClientRectangle, -2, -2);
                int radius = Math.Min(rect.Height / 2, 10);
                if (radius < 1) return;
                bool arrow = Text == "⌃" || Text == "⌄";
                var fill = primary
                    ? Enabled ? (down ? Color.FromArgb(170, 186, 245) : over ? Color.FromArgb(222, 229, 255) : Accent) : Color.FromArgb(50, 55, 70)
                    : over || Focused || !arrow ? Color.FromArgb(65, 70, 84) : Color.FromArgb(42, 47, 58);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = new GraphicsPath())
                using (var brush = new SolidBrush(fill))
                {
                    int d = radius * 2;
                    path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
                    path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
                    path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                    path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
                    path.CloseFigure();
                    e.Graphics.SmoothingMode = SmoothingMode.None;
                    e.Graphics.FillPath(brush, path);
                }
                if (arrow)
                {
                    var middle = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                    int direction = Text == "⌄" ? 1 : -1;
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var pen = new Pen(Ink, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        e.Graphics.DrawLines(pen, new[] { new Point(middle.X - 5, middle.Y - 2 * direction),
                            new Point(middle.X, middle.Y + 3 * direction), new Point(middle.X + 5, middle.Y - 2 * direction) });
                }
                else
                {
                    bool leftAligned = TextAlign == ContentAlignment.MiddleLeft;
                    if (leftAligned) rect.Inflate(-8, 0);
                    var color = primary && Enabled ? Color.FromArgb(27, 34, 54) : leftAligned ? ForeColor : Subtle;
                    TextRenderer.DrawText(e.Graphics, Text, Font, rect, color,
                        (leftAligned ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter) |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                }
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(rect, -4, -4), primary && Enabled ? Color.Black : Ink, fill);
            }
        }

        private void StripPressed(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            pressedAt = Cursor.Position;
            ((Control)sender).Capture = true;
        }

        private void StripMoved(object sender, MouseEventArgs e)
        {
            if (!pressedAt.HasValue || e.Button != MouseButtons.Left) return;
            var at = pressedAt.Value;
            var cursor = Cursor.Position;
            if (Math.Abs(cursor.X - at.X) < SystemInformation.DragSize.Width / 2 &&
                Math.Abs(cursor.Y - at.Y) < SystemInformation.DragSize.Height / 2) return;
            pressedAt = null;
            BeginDrag();
        }

        private void StripReleased(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !pressedAt.HasValue) return;
            pressedAt = null;
            ((Control)sender).Capture = false;
            if (Bounds.Contains(Cursor.Position)) OpenDetails();
        }

        private void MoveWindow(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) BeginDrag();
        }

        private void BeginDrag()
        {
            ReleaseCapture();
            SendMessage(Handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
        }

        private static Icon CreateTrayIcon()
        {
            using (var bitmap = new Bitmap(32, 32))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                SignalMark.Draw(graphics, new Rectangle(0, 0, 32, 32));
                var handle = bitmap.GetHicon();
                try { using (var icon = Icon.FromHandle(handle)) return (Icon)icon.Clone(); }
                finally { DestroyIcon(handle); }
            }
        }

        private sealed class SignalMark : Control
        {
            protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); Draw(e.Graphics, ClientRectangle); }
            public static void Draw(Graphics g, Rectangle rect)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var state = g.Save();
                g.TranslateTransform(rect.X, rect.Y);
                g.ScaleTransform(rect.Width / 32f, rect.Height / 32f);
                using (var fill = new SolidBrush(Accent)) g.FillEllipse(fill, 1, 1, 30, 30);
                using (var line = new Pen(Color.White, 1.8f) { LineJoin = LineJoin.Round })
                    g.DrawLines(line, new[] { new Point(6, 17), new Point(11, 17), new Point(14, 10), new Point(18, 23), new Point(21, 15), new Point(26, 15) });
                g.Restore(state);
            }
        }

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    }
}
