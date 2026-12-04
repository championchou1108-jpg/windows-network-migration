using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OpenAIProxyMonitor
{
    internal sealed class GlassBackdrop : NativeWindow, IDisposable
    {
        private Size lastSize;
        private Rectangle lastBounds;
        private bool lastCompact, lastTopMost, shown;
        private readonly RippleTrail trail = new RippleTrail();
        private readonly EdgeReflection reflection = new EdgeReflection();
        private bool effectsChanged;
        private long lastTick, lastPaint;
        private Bitmap backdrop;
        private Bitmap frame;
        private GlassRefraction refraction;
        public Action ShowMenu;
        public Action StartDrag;
        public Action CompactClick;
        public Action PointerMoved;
        private Point? press;

        public bool UpdatePointer(Form window, bool inside)
        {
            long now = Stopwatch.GetTimestamp();
            double seconds = lastTick == 0 ? .016 : (double)(now - lastTick) / Stopwatch.Frequency;
            lastTick = now;
            if (!SystemInformation.IsMenuAnimationEnabled || SystemInformation.HighContrast)
            {
                bool clearLight = reflection.Strength > 0;
                reflection.Reset();
                effectsChanged |= trail.Clear() || clearLight;
            }
            else
            {
                var pointer = window.PointToClient(Cursor.Position);
                effectsChanged |= reflection.Advance(pointer, inside, seconds);
                effectsChanged |= trail.Advance(pointer, inside, seconds, window.Width / (float)(lastCompact ? MonitorWindow.StripWidth : MonitorWindow.PanelWidth));
            }
            return effectsChanged && (now - lastPaint >= Stopwatch.Frequency / 72 || (!trail.Active && reflection.Strength == 0));
        }

        public bool IsSettling { get { return trail.Active || reflection.IsSettling || effectsChanged; } }

        public void Align(Form window, bool compact, bool restack = false)
        {
            if (!window.Visible) { Hide(); return; }
            if (Handle == IntPtr.Zero)
                CreateHandle(new CreateParams { Caption = "OpenAI monitor backdrop", Style = unchecked((int)0x80000000),
                    ExStyle = 0x00080000 | 0x08000000 | 0x00000080, Parent = IntPtr.Zero });
            bool sizeChanged = lastSize != window.Size || lastCompact != compact;
            if (sizeChanged) { trail.Clear(); reflection.Reset(); }
            if (!shown || sizeChanged || effectsChanged)
            {
                if (backdrop == null || sizeChanged)
                {
                    if (backdrop != null) backdrop.Dispose();
                    if (frame != null) frame.Dispose();
                    backdrop = Render(window.Size, compact);
                    frame = new Bitmap(window.Width, window.Height, PixelFormat.Format32bppPArgb);
                    refraction = new GlassRefraction(backdrop, compact);
                }
                if (trail.Active || reflection.Strength > 0)
                {
                    Compose(frame, backdrop, compact, reflection, refraction, trail);
                    Upload(frame, window.Location);
                }
                else Upload(backdrop, window.Location);
                lastSize = window.Size;
                lastCompact = compact;
                effectsChanged = false;
                lastPaint = Stopwatch.GetTimestamp();
            }
            if (restack || !shown || lastBounds != window.Bounds || lastTopMost != window.TopMost)
            {
                SetWindowPos(Handle, window.Handle, window.Left, window.Top, window.Width, window.Height, 0x0010 | 0x0040);
                lastBounds = window.Bounds;
                lastTopMost = window.TopMost;
            }
            shown = true;
        }

        public void Hide()
        {
            if (shown && Handle != IntPtr.Zero) ShowWindow(Handle, 0);
            if (press.HasValue) { press = null; ReleaseCapture(); }
            trail.Clear();
            reflection.Reset();
            effectsChanged = false;
            lastTick = lastPaint = 0;
            shown = false;
        }

        public static Bitmap Render(Size size, bool compact)
        {
            var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                float scale = size.Width / (float)(compact ? MonitorWindow.StripWidth : MonitorWindow.PanelWidth);
                var rect = new RectangleF(1, 1, size.Width - 2, size.Height - 2);
                bool solid = SystemInformation.HighContrast;
                using (var path = Rounded(rect, (compact ? 18 : 25) * scale))
                using (var fill = new LinearGradientBrush(rect, Color.FromArgb(solid ? 255 : 226, 37, 41, 48),
                    Color.FromArgb(solid ? 255 : 214, 19, 23, 29), LinearGradientMode.ForwardDiagonal))
                using (var edge = new Pen(Color.FromArgb(66, 217, 224, 241), Math.Max(1, scale)))
                {
                    graphics.FillPath(fill, path);
                    if (!solid)
                    {
                        var state = graphics.Save();
                        graphics.SetClip(path);
                        PaintGrain(graphics, size);
                        graphics.Restore(state);
                    }
                    graphics.DrawPath(edge, path);
                }
                if (!compact)
                {
                    using (var divider = new Pen(Color.FromArgb(44, 203, 214, 233)))
                    {
                        graphics.DrawLine(divider, 25 * scale, 248 * scale, size.Width - 25 * scale, 248 * scale);
                        graphics.DrawLine(divider, 25 * scale, 498 * scale, size.Width - 25 * scale, 498 * scale);
                    }
                }
            }
            return bitmap;
        }

        public static void PaintReflection(Graphics graphics, Size size, bool compact, EdgeReflection reflection)
        {
            if (reflection.Strength <= 0) return;
            float scale = size.Width / (float)(compact ? MonitorWindow.StripWidth : MonitorWindow.PanelWidth);
            var bounds = new RectangleF(1, 1, size.Width - 2, size.Height - 2);
            float corner = (compact ? 18 : 25) * scale;
            var light = reflection.Center;
            var state = graphics.Save();
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var rim = Rounded(bounds, corner))
            {
                graphics.SetClip(rim, CombineMode.Intersect);
                PaintEdge(graphics, rim, new RectangleF(0, 0, size.Width, size.Height / 2f), light.X, light.Y, true, scale, reflection.Strength, compact);
                PaintEdge(graphics, rim, new RectangleF(0, size.Height / 2f, size.Width, size.Height / 2f),
                    light.X, size.Height - light.Y, true, scale, reflection.Strength, compact);
                if (!compact)
                {
                    PaintEdge(graphics, rim, new RectangleF(0, corner, size.Width / 2f, size.Height - corner * 2),
                        light.Y, light.X, false, scale, reflection.Strength, false);
                    PaintEdge(graphics, rim, new RectangleF(size.Width / 2f, corner, size.Width / 2f, size.Height - corner * 2),
                        light.Y, size.Width - light.X, false, scale, reflection.Strength, false);
                }
            }
            graphics.Restore(state);
        }

        private static void PaintEdge(Graphics graphics, GraphicsPath rim, RectangleF area, float along, float distance,
            bool horizontal, float scale, float strength, bool compact)
        {
            double proximity = Math.Exp(-Math.Max(0, distance) / ((compact ? 32 : 105) * scale));
            int alpha = (int)(118 * strength * proximity);
            if (alpha < 2) return;
            float reach = (float)((compact ? 60 : 84) + (1 - proximity) * 48) * scale;
            var range = horizontal ? new RectangleF(along - reach, area.Y, 2 * reach, area.Height)
                : new RectangleF(area.X, along - reach, area.Width, 2 * reach);
            area.Intersect(range);
            if (area.Width <= 0 || area.Height <= 0) return;
            var state = graphics.Save();
            graphics.SetClip(area, CombineMode.Intersect);
            var from = horizontal ? new PointF(along - reach, 0) : new PointF(0, along - reach);
            var to = horizontal ? new PointF(along + reach, 0) : new PointF(0, along + reach);
            using (var gradient = new LinearGradientBrush(from, to, Color.Transparent, Color.Transparent))
            {
                var tint = Color.FromArgb(214, 228, 255);
                var stops = new[] { 0f, .19f, .37f, .5f, .63f, .81f, 1f };
                var levels = new[] { 0, alpha / 12, alpha / 2, alpha, alpha / 2, alpha / 12, 0 };
                gradient.InterpolationColors = new ColorBlend { Positions = stops, Colors = Array.ConvertAll(levels, a => Color.FromArgb(a / 5, tint)) };
                using (var feather = new Pen(gradient, 7 * scale)) graphics.DrawPath(feather, rim);
                gradient.InterpolationColors = new ColorBlend { Positions = stops, Colors = Array.ConvertAll(levels, a => Color.FromArgb(a, tint)) };
                using (var edge = new Pen(gradient, (compact ? 3.2f : 2.7f) * scale)) graphics.DrawPath(edge, rim);
            }
            graphics.Restore(state);
        }

        public static void Compose(Bitmap target, Bitmap material, bool compact, EdgeReflection reflection,
            GlassRefraction refraction, RippleTrail trail)
        {
            using (var graphics = Graphics.FromImage(target))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.DrawImageUnscaled(material, 0, 0);
            }
            refraction.Apply(target, trail);
            using (var graphics = Graphics.FromImage(target)) PaintReflection(graphics, target.Size, compact, reflection);
        }

        private static void PaintGrain(Graphics graphics, Size size)
        {
            var random = new Random(714);
            using (var light = new SolidBrush(Color.FromArgb(10, 255, 255, 255)))
            using (var dark = new SolidBrush(Color.FromArgb(16, 9, 12, 17)))
                for (int i = 0; i < size.Width * size.Height / 9; i++)
                    graphics.FillRectangle(i % 3 == 0 ? dark : light, random.Next(size.Width), random.Next(size.Height), 1, 1);
        }

        private static GraphicsPath Rounded(RectangleF rect, float radius)
        {
            float d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void Upload(Bitmap bitmap, Point location)
        {
            var screen = GetDC(IntPtr.Zero);
            var memory = CreateCompatibleDC(screen);
            var native = bitmap.GetHbitmap(Color.FromArgb(0));
            var original = SelectObject(memory, native);
            try
            {
                var dest = new NativePoint { X = location.X, Y = location.Y };
                var zero = new NativePoint();
                var size = new NativePoint { X = bitmap.Width, Y = bitmap.Height };
                var blend = new Blend { Alpha = 255, Format = 1 };
                if (!UpdateLayeredWindow(Handle, screen, ref dest, ref size, memory, ref zero, 0, ref blend, 2))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                SelectObject(memory, original);
                DeleteObject(native);
                DeleteDC(memory);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            if (frame != null) { frame.Dispose(); frame = null; }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0200 && PointerMoved != null) PointerMoved();
            if (message.Msg == 0x0205 && ShowMenu != null) { ShowMenu(); return; }
            if (message.Msg == 0x0201 && lastCompact)
            {
                press = Cursor.Position;
                SetCapture(Handle);
                return;
            }
            if (message.Msg == 0x0200 && press.HasValue &&
                (Math.Abs(press.Value.X - Cursor.Position.X) >= SystemInformation.DragSize.Width / 2 ||
                 Math.Abs(press.Value.Y - Cursor.Position.Y) >= SystemInformation.DragSize.Height / 2))
            {
                press = null;
                ReleaseCapture();
                if (StartDrag != null) StartDrag();
                return;
            }
            if (message.Msg == 0x0202 && press.HasValue)
            {
                press = null;
                ReleaseCapture();
                if (CompactClick != null) CompactClick();
                return;
            }
            if (message.Msg == 0x0215) press = null;
            if (message.Msg == 0x0201 && StartDrag != null) { StartDrag(); return; }
            base.WndProc(ref message);
        }

        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct Blend { public byte Operation, Flags, Alpha, Format; }
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr destination, ref NativePoint position, ref NativePoint size, IntPtr source, ref NativePoint sourcePosition, uint key, ref Blend blend, uint flags);
    }

    internal sealed class EdgeReflection
    {
        public PointF Center { get; private set; }
        public float Strength { get; private set; }
        public bool IsSettling { get; private set; }

        public bool Advance(PointF pointer, bool inside, double seconds)
        {
            var previous = Center;
            float oldLight = Strength;
            seconds = Math.Min(.12, Math.Max(0, seconds));
            if (inside)
            {
                if (Strength == 0) Center = pointer;
                float mix = Ease(seconds, .019);
                Center = new PointF(Center.X + (pointer.X - Center.X) * mix, Center.Y + (pointer.Y - Center.Y) * mix);
                if (Math.Abs(pointer.X - Center.X) + Math.Abs(pointer.Y - Center.Y) < .3f) Center = pointer;
            }
            Strength += ((inside ? 1 : 0) - Strength) * Ease(seconds, inside ? .033 : .072);
            if (inside && Strength > .995f) Strength = 1;
            if (!inside && Strength < .008f) Strength = 0;
            IsSettling = inside ? Strength < 1 || Math.Abs(pointer.X - Center.X) + Math.Abs(pointer.Y - Center.Y) > .6f : Strength > 0;
            return Math.Abs(oldLight - Strength) > .001f || (Strength > 0 && previous != Center);
        }

        public void Reset() { Strength = 0; IsSettling = false; }
        private static float Ease(double seconds, double timeConstant) { return (float)(1 - Math.Exp(-seconds / timeConstant)); }
    }
}
