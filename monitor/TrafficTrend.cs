using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace OpenAIProxyMonitor
{
    internal sealed class TrafficTrend : Control
    {
        private readonly Queue<double[]> samples = new Queue<double[]>(30);

        public TrafficTrend() { DoubleBuffered = true; }

        public void Clear()
        {
            samples.Clear();
            Invalidate();
        }

        public void Add(double upload, double download)
        {
            if (samples.Count == 30) samples.Dequeue();
            samples.Enqueue(new[] { upload, download });
            if (Visible) Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var plot = Rectangle.Inflate(ClientRectangle, -2, -3);
            if (plot.Width < 1 || plot.Height < 1) return;
            var points = samples.ToArray();
            var values = points.SelectMany(p => p).Where(v => !double.IsNaN(v));
            double max = Math.Max(1000, values.DefaultIfEmpty(0).Max());
            using (var grid = new Pen(Color.FromArgb(70, 76, 92)))
            {
                grid.DashStyle = DashStyle.Dot;
                e.Graphics.DrawLine(grid, plot.Left, plot.Top + plot.Height / 2, plot.Right, plot.Top + plot.Height / 2);
                e.Graphics.DrawLine(grid, plot.Left, plot.Bottom, plot.Right, plot.Bottom);
            }
            DrawSeries(e.Graphics, plot, points, 1, max, Color.FromArgb(166, 184, 236));
            DrawSeries(e.Graphics, plot, points, 0, max, Color.FromArgb(118, 190, 171));
        }

        private static void DrawSeries(Graphics graphics, Rectangle plot, double[][] points, int series, double max, Color color)
        {
            using (var line = new Pen(color, 1.75f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                PointF? last = null;
                for (int i = 0; i < points.Length; i++)
                {
                    if (double.IsNaN(points[i][series])) { last = null; continue; }
                    var pixel = new PointF(plot.Right - (points.Length - 1 - i) * plot.Width / 29f,
                        plot.Bottom - (float)(points[i][series] / max) * plot.Height);
                    if (last.HasValue) graphics.DrawLine(line, last.Value, pixel);
                    last = pixel;
                }
            }
        }
    }

    internal sealed class TrafficRates
    {
        private Dictionary<string, ObservedConnection> previous = new Dictionary<string, ObservedConnection>();
        private DateTime sampled;
        public double Up, Down;
        public DateTime Recent;
        public bool Known;
        public int Counted;

        public void Update(ObservedConnection[] connections, bool available, bool includeNew, DateTime now)
        {
            Up = Down = 0;
            Counted = 0;
            if (available && sampled != DateTime.MinValue)
            {
                foreach (var current in connections)
                {
                    ObservedConnection old;
                    if (!current.HasCounters || (!previous.TryGetValue(current.Id, out old) && !includeNew)) continue;
                    Counted++;
                    Up += Math.Max(0, current.Upload - (old == null ? 0 : old.Upload));
                    Down += Math.Max(0, current.Download - (old == null ? 0 : old.Download));
                }
                var elapsed = Math.Max(0.3, (now - sampled).TotalSeconds);
                Up /= elapsed;
                Down /= elapsed;
                if (Up + Down > 0) Recent = now;
            }
            Known = available && (Counted > 0 || connections.Length == 0);
            sampled = available ? now : DateTime.MinValue;
            previous = available ? connections.Where(c => c.HasCounters).ToDictionary(c => c.Id) : new Dictionary<string, ObservedConnection>();
        }
    }
}
