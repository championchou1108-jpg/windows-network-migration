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
            if (args.Length == 1 && args[0] == "--preview-widget")
            {
                using (var window = new MonitorWindow(true, true)) Application.Run(window);
                return 0;
            }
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
            if (mode == "--preview" || mode == "--preview-strip" || mode == "--preview-hover" ||
                mode == "--preview-strip-hover" || mode == "--preview-demo")
            {
                using (var form = new MonitorWindow(true, mode == "--preview-demo"))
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
        internal const int PanelWidth = 400, PanelHeight = 558, StripWidth = 288, StripHeight = 53;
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
        private readonly Label[,] rankRows = new Label[5, 4];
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
        private readonly bool preview, interactivePreview;
        private bool InteractiveWindow { get { return !preview || interactivePreview; } }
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
        private Size fullSize, stripSize;
        private int rowStart, rowHeight, motionFrame;
        private DateTime motionStarted;
        private readonly int[] rankOffset = new int[5];
        private Point? pressedAt;

        protected override bool ShowWithoutActivation { get { return true; } }

        public MonitorWindow(bool previewOnly, bool interactive = false)
        {
            preview = previewOnly;
            interactivePreview = interactive;
            Text = interactivePreview ? "OpenAI 转发预览" : "OpenAI 转发";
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

            modelButton = MakeButton("Codex 模型  查看明细", 22, 253, 356, 33, false);
            modelButton.TextAlign = ContentAlignment.MiddleLeft;
            ((OverlayButton)modelButton).TrailingChevron = true;
            modelButton.AccessibleName = "查看 Codex 模型路由";
            modelButton.Click += delegate { ShowModelDetails(); };

            listTitle = Put("节点排名", 22, 292, 112, 28, 12, Ink, true);
            allRanksButton = MakeButton("总榜", 136, 293, 48, 28, false);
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
            historyButton = MakeButton("断线", 187, 293, 80, 28, false);
            historyButton.AccessibleName = "打开断线记录";
            tips.SetToolTip(historyButton, historyButton.AccessibleName);
            historyButton.Click += delegate { ToggleHistory(); };
            rankInfo = Put("", 269, 293, 109, 26, 10, Subtle, false);
            rankInfo.TextAlign = ContentAlignment.MiddleRight;
            for (int i = 0; i < 5; i++)
            {
                int y = 327 + i * 32;
                rankRows[i, 0] = Put("", 22, y, 207, 30, 11, Ink, false);
                rankRows[i, 1] = Put("", 232, y, 49, 30, 10, Ink, false);
                rankRows[i, 2] = Put("", 284, y, 79, 30, 10, Ink, false);
                rankRows[i, 2].TextAlign = ContentAlignment.MiddleRight;
                rankRows[i, 3] = Put("›", 365, y, 16, 30, 12, Accent, true);
                rankRows[i, 3].Visible = false;
                int row = i;
                incidentButtons[i] = MakeButton("", 111, y, 167, 29, false);
                incidentButtons[i].Visible = false;
                incidentButtons[i].Click += delegate { ShowIncident(row); };
                for (int col = 0; col < rankRows.GetLength(1); col++)
                    rankRows[i, col].Click += delegate { OpenRankRow(row); };
            }
            progress = Put("等待测速", 22, 513, 242, 31, 10, Subtle, false);
            rankButton = MakeButton("开始测速", 273, 509, 105, 37, true);
            rankButton.Enabled = false;
            rankButton.Click += delegate
            {
                if (preview) return;
                if (probing != null) { probing.Cancel(); return; }
                if (latest != null) StartProbe(latest);
            };

            expanded = Controls.Cast<Control>().ToArray();
            stripLine = Put("待检测", 24, 8, 98, 37, 10.5F, Ink, true);
            stripDown = Put("↓ —", 122, 8, 63, 37, 10F, Ink, true);
            stripUp = Put("↑ —", 185, 8, 63, 37, 10F, Ink, true);
            stripDot = Put("●", 10, 8, 15, 37, 7, Good, true);
            expandButton = MakeButton("⌄", 249, 10, 29, 32, false);
            expandButton.AccessibleName = "展开详情";
            ((OverlayButton)expandButton).AlwaysShow = true;
            tips.SetToolTip(expandButton, expandButton.AccessibleName);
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

            if (InteractiveWindow)
            {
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
            }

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
                rankInfo.Text = "剩余 03:46";
                progress.Text = "长测中 · 5 条线路";
                rankButton.Text = "停止测速";
                rankButton.Enabled = true;
                Row(0, "1    美国 Y02", "6/6", "在线", true);
                Row(1, "2    英国 Y01", "6/6", "在线", false);
                Row(2, "3    澳大利亚 Y01", "6/6", "在线", false);
                Row(3, "4    日本 Y10", "5/6", "重连 1 次", false);
                Row(4, "5    日本 Y09", "4/6", "响应超时", false);
                for (int i = 0; i < 5; i++)
                    rankRows[i, 3].Visible = true;
                stripLine.Text = "美国 Y02";
                stripDown.Text = "↓ 18.2K";
                stripUp.Text = "↑ 1.4K";
                if (interactivePreview) SetDemoData();
                return;
            }

            monitor = new LocalMonitor();
            ranker = new Ranker(monitor.Clash);
            lastRank = RankingStore.Read();
            if (lastRank != null) ShowCompletedProbe(lastRank);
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
                        if (probing == null) ShowCompletedProbe(stored);
                        UpdateRankingDetails();
                    }
                    lastRankingWrite = rankWrite;
                }
                var now = DateTime.UtcNow;
                latest = next;
                clashRates.Update(next.Connections, next.CanReadConnections, true, now);
                directRates.Update(next.DirectConnections, next.CanReadDirect, false, now);
                PushTrend(next);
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
            tips.SetToolTip(progress, "");
            try
            {
                var updates = new Progress<ProbeProgress>(s =>
                {
                    if (exiting || probing != run || run.IsCancellationRequested) return;
                    running = s;
                    if (s.IsScreening) currentScreen = s;
                    UpdateRankingDetails();
                    if (latest != null) RefreshView(latest, DateTime.UtcNow);
                });
                var result = await ranker.Run(roster, updates, run.Token, includeDirect: reading.CanProbeDirect);
                lastRank = result;
                ShowCompletedProbe(result);
                try { await Task.Run(() => RankingStore.Save(result), run.Token); }
                catch (IOException) { tips.SetToolTip(progress, "本轮结果只保留在窗口中"); }
                catch (UnauthorizedAccessException) { tips.SetToolTip(progress, "本轮结果只保留在窗口中"); }
            }
            catch (OperationCanceledException) { if (!exiting) progress.Text = "本轮测速已停止"; }
            catch (Exception error)
            {
                if (!exiting)
                {
                    progress.Text = "测速中断 · " + (error is IOException ? error.Message : "探测未能完成");
                    tips.SetToolTip(progress, progress.Text);
                }
            }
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

        private void ShowCompletedProbe(Ranking result)
        {
            int retested = result.Scores.Count(s => s.Samples.Length > 0);
            int longTested = result.Scores.Count(s => s.LongCount > 0);
            progress.Text = "初测 " + result.Screened + " · 复测 " + retested + " · 长测 " + longTested;
            string outcome = result.Notice ?? (result.Recommended == null ? "没有达到推荐门槛的线路" : "已标出推荐线路");
            if (longTested == 0 && result.Notice != null) progress.Text = result.Notice;
            tips.SetToolTip(progress, "初测通过 " + result.PassedScreen + " 条 · 复测 " + retested + " 条 · 长测 " + longTested +
                " 条" + Environment.NewLine + outcome);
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
            var latestFault = new[] { current.RecentCodexFault, direct ? null : current.RecentClashFault, direct ? null : current.RecentLocalFault }
                .Where(item => item != null).OrderByDescending(item => item.At).FirstOrDefault();
            var visible = direct ? current.DirectConnections : current.Connections;
            bool available = direct ? current.CanReadDirect : current.CanReadConnections;
            bool recentTraffic = (now - lastTraffic).TotalSeconds < 3;
            bool fault = IsRecentIncident(latestFault, now);
            if (current.Internet == false) SetStatus("网络中断", Warning);
            else if (!direct && current.Roster == null) SetStatus("Clash 不可用", Warning);
            else if (fault) SetStatus(recentTraffic ? "有流量 · 近期有异常" : "近期有连接异常", Warning);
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
            evidence.Text = fault ? latestFault.Status + " · " + Clock(latestFault.At) :
                available ? visible.Length + " 条连接" + (direct && rates.Counted > 0 && rates.Counted < visible.Length ? " · " + rates.Counted + " 条计速" : "") : "";
            evidence.ForeColor = fault ? Warning : Subtle;
            string timestamp = "最近收发 " + Clock(lastTraffic);
            string lastIncident = latestFault == null ? "" : Environment.NewLine + "最近异常 " + Clock(latestFault.At) + " · " + latestFault.Stage + " · " + latestFault.Description;
            tips.SetToolTip(evidence, timestamp + lastIncident + (current.CanReadCodex ? "" : Environment.NewLine + "Codex 日志暂不可读"));
            string modelLine = UpdateModelSummary(current);
            tips.SetToolTip(stripLine, details + Environment.NewLine + summary.Text + lastIncident + Environment.NewLine + modelLine);

            ShowRate(downValue, downUnit, rates.Down, rates.Known);
            ShowRate(upValue, upUnit, rates.Up, rates.Known);
            stripLine.Text = statusDot.ForeColor == Warning ? summary.Text :
                direct ? "直连 · " + visible.Length + " 条" : routes.Length == 0 ? "暂无流量" : routes.Length == 1 ? ShortNode(routes[0], 12) : "多条线路";
            stripDown.Text = rates.Known ? "↓ " + CompactRate(rates.Down) : "↓ —";
            stripUp.Text = rates.Known ? "↑ " + CompactRate(rates.Up) : "↑ —";
            stripDot.ForeColor = statusDot.ForeColor;
            if (probing == null) rankButton.Enabled = !interactivePreview && (current.Roster != null || current.CanProbeDirect);

            if (showHistory) { PaintHistory(current); return; }

            Ranking shown = lastRank;
            if (running != null)
            {
                bool isLong = running.Phase == ProbePhase.Long;
                listTitle.Text = running.IsScreening ? "入口初测" : running.Phase == ProbePhase.Retest ? "入口复测" :
                    isLong || running.Phase == ProbePhase.PreparingLong ? "入口长测" : "节点排名";
                rankInfo.Text = running.IsScreening ? "通过 " + running.PassedScreen + " 条" :
                    isLong ? "剩余 " + Countdown(now, running.EndsUtc) : "临时排名";
                tips.SetToolTip(rankInfo, isLong ? "入口长测倒计时" : "");
                progress.Text = running.Stage;
                var scores = running.IsScreening ? running.Scores.Where(s => s.Screening > 0).Take(5).ToArray() : running.Scores;
                PaintRanks(scores, isLong, null, running.IsScreening);
                return;
            }
            listTitle.Text = "节点排名";
            tips.SetToolTip(rankInfo, "");
            rankInfo.Text = shown == null ? "" : Clock(shown.FinishedUtc) + ((now - shown.FinishedUtc).TotalMinutes > 15 ? " · 历史结果" : " 完成");
            string recommendation = shown == null || (now - shown.FinishedUtc).TotalMinutes > 15 ? null : shown.Recommended;
            if (recommendation != null && lastNodeFault != null && lastNodeFault.At > shown.FinishedUtc && current.Roster != null &&
                recommendation == current.Roster.ProfileId + "|" + lastNodeFault.Node)
                recommendation = null;
            var ranked = shown == null ? null : shown.Scores.Where(s => s.LongCount > 0 || s.Passed > 0 || s.Screening > 0).ToArray();
            if (shown != null && ranked.Length == 0) ranked = shown.Scores;
            PaintRanks(ranked, false, recommendation, completed: shown != null);
        }

        internal static bool IsRecentIncident(NodeFault incident, DateTime now)
        {
            return incident != null && incident.At <= now && now - incident.At < TimeSpan.FromMinutes(1);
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
                rankRows[i, 2].Width = (showHistory ? 94 : 79) * fullSize.Width / PanelWidth;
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

        private void SetDemoData()
        {
            ShowHistoryPreview();
            var now = DateTime.UtcNow;
            var nodes = new[] { "美国 Y02", "英国 Y01", "澳大利亚 Y01", "日本 Y10", "日本 Y09" };
            var scores = nodes.Select((node, index) => new NodeScore {
                Node = node, Subscription = "示例订阅", Screening = 120 + index * 17,
                Samples = Enumerable.Range(0, 6).Select(i => i < 6 - Math.Max(0, index - 2) ? 150 + index * 24 : 0).ToArray(),
                LongSamples = index < 3 ? new[] { 160, 185, 172 } : new[] { 208, 0, 242 }
            }).ToArray();
            lastRank = new Ranking { Scores = scores, FinishedUtc = now, LoadedSubscriptions = 1, Screened = nodes.Length, PassedScreen = nodes.Length };
            latest.CanReadModelRoutes = true;
            latest.ModelRoutes = new[] { new ModelRoute { Requested = "示例模型", Title = "预览对话", Running = true } };
            ToggleHistory();
            summary.Text = "交互预览 · 示例数据";
            actual.Text = "美国 Y02";
            stripLine.Text = "交互预览";
            ShowRate(downValue, downUnit, 18200, true);
            ShowRate(upValue, upUnit, 1400, true);
            rankButton.Text = "开始测速";
            rankButton.Enabled = false;
            progress.Text = "示例测速结果";
            widgetMenu.Items[1].Enabled = false;
            var workArea = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(workArea.Left + 24, workArea.Top + 48);
        }

        private void PaintHistory(Reading current)
        {
            listTitle.Text = showNetworkHistory ? "网络异常" : "对话断线";
            allRanksButton.Text = showNetworkHistory ? "对话" : "网络";
            allRanksButton.AccessibleName = showNetworkHistory ? "查看 Codex 对话断线" : "查看本机与 Clash 网络异常";
            tips.SetToolTip(allRanksButton, allRanksButton.AccessibleName);
            rankInfo.Text = "最近 5 条";
            tips.SetToolTip(rankInfo, "");
            displayedIncidents = showNetworkHistory ? current.NetworkIncidents : current.CodexIncidents;
            RefreshIncidentButtons();
            for (int i = 0; i < 5; i++)
            {
                var item = displayedIncidents.ElementAtOrDefault(i);
                Row(i, item == null ? (i == 0 ? "暂无记录" : "") : item.At.ToLocalTime().ToString("HH:mm:ss"),
                    "", item == null ? "" : item.Status, false);
                SetRowAction(i, item != null, item == null ? "" : "查看明细 · " + item.HistoryTitle + " · " + item.Status);
            }
        }

        private void RefreshIncidentButtons()
        {
            for (int i = 0; i < incidentButtons.Length; i++)
            {
                var item = showHistory ? displayedIncidents.ElementAtOrDefault(i) : null;
                rankRows[i, 1].Visible = !compact && !showHistory;
                rankRows[i, 3].Visible = !compact && !showHistory && previousRanks[i] != null;
                var button = incidentButtons[i];
                button.Visible = !compact && item != null;
                if (item == null) continue;
                string label = "查看明细 · " + item.HistoryTitle + " · " + item.Status;
                button.Text = item.HistoryTitle;
                button.AccessibleName = label;
                tips.SetToolTip(button, label);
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
            modelButton.Text = "Codex 模型  " + caption;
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
            else if (InteractiveWindow) modelDetails.Show(this);
        }

        private void ShowIncident(int row)
        {
            var item = showHistory ? displayedIncidents.ElementAtOrDefault(row) : null;
            if (item == null) return;
            if (incidentDetails == null || incidentDetails.IsDisposed)
                incidentDetails = new IncidentDetails();
            incidentDetails.SetIncident(item);
            if (incidentDetails.Visible) incidentDetails.Activate();
            else if (InteractiveWindow) incidentDetails.Show(this);
        }

        private void OpenRankRow(int row)
        {
            if (showHistory) ShowIncident(row);
            else if (previousRanks[row] != null) ShowAllRanks(previousRanks[row]);
        }

        private void SetRowAction(int row, bool enabled, string tooltip)
        {
            rankRows[row, 3].Visible = !compact && !showHistory && enabled;
            for (int col = 0; col < rankRows.GetLength(1); col++)
            {
                var control = rankRows[row, col];
                control.Cursor = enabled ? Cursors.Hand : Cursors.Default;
                if (tips.GetToolTip(control) != tooltip) tips.SetToolTip(control, tooltip);
            }
        }

        private void PaintRanks(NodeScore[] scores, bool longTest, string recommended, bool initial = false, bool completed = false)
        {
            var upcoming = new string[5];
            bool reorder = false;
            for (int i = 0; i < 5; i++)
            {
                if (scores == null || i >= scores.Length)
                {
                    var empty = initial ? "等待初测通过" : completed ? "本轮无可显示的线路" : probing == null ? "等待测速" : "";
                    Row(i, i == 0 ? empty : "", "", "", false);
                    SetRowAction(i, false, "");
                    continue;
                }
                var score = scores[i];
                upcoming[i] = score.Key;
                bool pick = score.Key == recommended;
                string node = (i + 1) + "    " + ShortNode(score.Node, pick ? 17 : 20) + (pick ? "  推荐" : "");
                bool measuredLong = longTest || (completed && score.LongCount > 0);
                bool measuredInitial = initial || (completed && !measuredLong && score.Passed == 0);
                string count = initial ? "" : measuredLong ? score.LongPassed + "/" + score.LongCount :
                    measuredInitial ? "初测" : score.Passed + "/6";
                int worst = measuredLong ? score.LongWorst : score.Worst;
                string status = longTest && running != null ? (score.LinkState == "在线" ? "入口有响应" : score.LinkState) :
                    worst > 0 ? worst + " ms" : measuredLong ? score.LinkState : "等待响应";
                if (longTest && running != null && score.Connections > 1 && score.LinkState == "在线") status = "重连 " + (score.Connections - 1) + " 次";
                Row(i, node, count, measuredInitial ? (score.Screening > 0 ? score.Screening + " ms" : "未通过") : status, pick);
                string title = string.IsNullOrEmpty(score.Subscription) ? score.Node : score.Subscription + " · " + score.Node;
                SetRowAction(i, true, title + Environment.NewLine + "点击查看该线路的测速结果");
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

        private void ShowAllRanks(string nodeKey = null)
        {
            if (rankingDetails == null || rankingDetails.IsDisposed)
            {
                rankingDetails = new RankingDetails(running != null && running.IsScreening);
                UpdateRankingDetails();
                if (InteractiveWindow) rankingDetails.Show(this);
            }
            else if (rankingDetails.Visible) rankingDetails.Activate();
            if (nodeKey != null) rankingDetails.SelectNode(nodeKey);
        }

        private void UpdateRankingDetails()
        {
            if (rankingDetails != null && !rankingDetails.IsDisposed)
                rankingDetails.SetResults(lastRank, currentScreen, running);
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
                    for (int col = 0; col < rankRows.GetLength(1); col++)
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
        private static string ShortNode(string value, int length)
        {
            value = Display(value).Trim().TrimStart('|', '｜', '│').TrimStart();
            return value.Length > length ? value.Substring(0, length - 1) + "…" : value;
        }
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
            if (InteractiveWindow) Activate();
        }

        private void AlignGlass(bool restack = false)
        {
            if (!InteractiveWindow || exiting || !IsHandleCreated) return;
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
            if (IsHandleCreated && InteractiveWindow)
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
            if (!((OverlayButton)expandButton).AlwaysShow || ((OverlayButton)expandButton).Reveal)
                throw new InvalidOperationException("expand affordance is visible before hover");
            SetHover(true);
            if (!((OverlayButton)expandButton).Reveal) throw new InvalidOperationException("hover reveals expand affordance");
            expandButton.PerformClick();
            if (!Visible || stripLine.Visible || !rankButton.Visible || ClientSize.Height != fullSize.Height)
                throw new InvalidOperationException("expand restores controls");
            UpdateModelSummary(new Reading { CanReadModelRoutes = true, ModelRoutes = new[] {
                new ModelRoute { Requested = "gpt-6.2-astra", Title = "主控示例", Running = true } } });
            if (!modelButton.Visible || modelButton.Bottom > listTitle.Top || !modelButton.Text.Contains("路由无记录") ||
                TextRenderer.MeasureText(modelButton.Text, modelButton.Font).Width > modelButton.Width - 45 ||
                !((OverlayButton)modelButton).TrailingChevron)
                throw new InvalidOperationException("model evidence fits the expanded panel");
            var time = DateTime.UtcNow;
            var clashIncident = new NodeFault { At = time.AddSeconds(-15), TargetHost = "chatgpt.com", TimedOut = true };
            var traffic = new Reading { Roster = new ProxyRoster(), CanReadConnections = true, RecentClashFault = clashIncident };
            var previousView = trafficView;
            trafficView = TrafficView.Clash;
            clashRates.Recent = time;
            RefreshView(traffic, time);
            if (summary.Text != "有流量 · 近期有异常" || !evidence.Text.Contains("出站超时") || !stripLine.Text.Contains("近期有异常"))
                throw new InvalidOperationException("new traffic does not hide a recent Clash timeout without node attribution");
            RefreshView(traffic, time.AddMinutes(1));
            if (statusDot.ForeColor == Warning || !tips.GetToolTip(evidence).Contains("最近异常"))
                throw new InvalidOperationException("older incidents stay available without a current warning");
            trafficView = previousView;
            var key = new Message();
            if (!ProcessCmdKey(ref key, Keys.Escape) || ClientSize != stripSize) throw new InvalidOperationException("Escape collapses the popup");
            OpenDetails();
            var named = new NodeScore { Node = "🇯🇵|日本-中转 02", Screening = 138, Samples = new[] { 180, 0, 190, 170, 0, 192 } };
            var sample = new Reading { CanReadConnections = true };
            foreach (var step in new[] { ProbePhase.Screening, ProbePhase.Retest, ProbePhase.Long })
            {
                running = new ProbeProgress { Phase = step, Stage = "验证", Scores = new[] { named }, EndsUtc = DateTime.UtcNow.AddMinutes(1) };
                RefreshView(sample, DateTime.UtcNow);
                if (!rankRows[0, 0].Text.Contains("日本-中转 02") ||
                    listTitle.Text != (step == ProbePhase.Screening ? "入口初测" : step == ProbePhase.Retest ? "入口复测" : "入口长测"))
                    throw new InvalidOperationException("The widget names the node during each test stage");
            }
            OpenRankRow(0);
            if (!rankRows[0, 3].Visible || rankingDetails == null || rankingDetails.SelectedNode != named.Key)
                throw new InvalidOperationException("clicking a projection row selects its node in the active leaderboard");
            var other = new NodeScore { Node = "美国 Y02", ProviderId = "other", Screening = 125, Samples = new[] { 145 } };
            running = new ProbeProgress { Phase = ProbePhase.Long, Stage = "长测更新", Scores = new[] { other, named } };
            UpdateRankingDetails();
            var liveTable = rankingDetails.Controls.OfType<ListView>().Single();
            if (liveTable.VirtualListSize != 2 || rankingDetails.SelectedNode != named.Key || liveTable.SelectedIndices[0] != 1)
                throw new InvalidOperationException("active leaderboard refresh keeps the selected node after reorder");
            running = null;
            lastRank = new Ranking { Scores = new[] { named }, Notice = "长测未完成", FinishedUtc = DateTime.UtcNow };
            RefreshView(sample, DateTime.UtcNow);
            if (!rankRows[0, 0].Text.Contains("日本-中转 02") || rankRows[0, 1].Text != "4/6")
                throw new InvalidOperationException("The widget retains completed retest results when long testing fails");
            lastRank = null;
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
            return new { passed = 20, transparency = true, hover = true, ripplePath = true, refraction = true, fadesOnStop = true,
                shortWake = true, edgeReflection = true, compact = true, expand = true, escape = true, namedStages = true,
                retainedResults = true, history = true, historyDetails = true, liveIncidents = true, minimize = true, close = true,
                idleExpand = true, rankRowNavigation = true, liveRankSelection = true };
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
            if (rankingDetails != null) rankingDetails.Dispose();
            if (incidentDetails != null) incidentDetails.Dispose();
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
            public bool AlwaysShow { get; set; }
            public bool TrailingChevron { get; set; }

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
                if (!AlwaysShow && !Reveal && !over && !(Focused && ShowFocusCues)) return;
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
                    using (var pen = new Pen(Reveal || over || Focused ? Ink : Subtle, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        e.Graphics.DrawLines(pen, new[] { new Point(middle.X - 5, middle.Y - 2 * direction),
                            new Point(middle.X, middle.Y + 3 * direction), new Point(middle.X + 5, middle.Y - 2 * direction) });
                }
                else
                {
                    bool leftAligned = TextAlign == ContentAlignment.MiddleLeft;
                    if (leftAligned) rect.Inflate(-8, 0);
                    var color = primary && Enabled ? Color.FromArgb(27, 34, 54) : leftAligned ? ForeColor : Subtle;
                    var textArea = rect;
                    if (TrailingChevron)
                    {
                        int x = rect.Right - 11, y = rect.Top + rect.Height / 2;
                        textArea.Width -= 25;
                        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                        using (var pen = new Pen(color, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                            e.Graphics.DrawLines(pen, new[] { new Point(x - 2, y - 4), new Point(x + 2, y), new Point(x - 2, y + 4) });
                    }
                    TextRenderer.DrawText(e.Graphics, Text, Font, textArea, color,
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
