using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace OpenAIProxyMonitor
{
    internal sealed class GlassRefraction
    {
        private readonly Size size;
        private readonly float scale, corner;
        private readonly int[] texture;
        private int[] pixels = new int[0];
        private float[] shiftX = new float[0], shiftY = new float[0], relief = new float[0];
        private readonly Wave[] waves = new Wave[RippleTrail.Capacity];

        public GlassRefraction(Bitmap backdrop, bool compact)
        {
            size = backdrop.Size;
            scale = size.Width / (float)(compact ? MonitorWindow.StripWidth : MonitorWindow.PanelWidth);
            corner = (compact ? 18 : 25) * scale;
            texture = new int[size.Width * size.Height];
            var source = backdrop.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                for (int y = 0; y < size.Height; y++)
                    Marshal.Copy(IntPtr.Add(source.Scan0, y * source.Stride), texture, y * size.Width, size.Width);
            }
            finally { backdrop.UnlockBits(source); }
        }

        public void Apply(Bitmap destination, RippleTrail trail)
        {
            if (!trail.Active) return;
            var bounds = Rectangle.Empty;
            for (int i = 0; i < trail.Count; i++)
            {
                var wave = new Wave(trail[i], scale, size);
                waves[i] = wave;
                if (!wave.Bounds.IsEmpty) bounds = bounds.IsEmpty ? wave.Bounds : Rectangle.Union(bounds, wave.Bounds);
            }
            if (bounds.IsEmpty) return;
            int length = bounds.Width * bounds.Height;
            if (shiftX.Length < length)
            {
                shiftX = new float[length]; shiftY = new float[length];
                relief = new float[length]; pixels = new int[length];
            }
            Array.Clear(shiftX, 0, length);
            Array.Clear(shiftY, 0, length);
            Array.Clear(relief, 0, length);
            for (int i = 0; i < trail.Count; i++) Accumulate(waves[i], bounds);

            for (int row = 0; row < bounds.Height; row++)
            {
                int y = bounds.Y + row;
                for (int col = 0; col < bounds.Width; col++)
                {
                    int x = bounds.X + col;
                    int at = row * bounds.Width + col;
                    int original = texture[y * size.Width + x];
                    pixels[at] = original;
                    if ((shiftX[at] == 0 && shiftY[at] == 0 && relief[at] == 0) || (original >> 24 & 255) < 195) continue;
                    float interior = Interior(x, y);
                    if (interior <= 0) continue;
                    float sampleX = x + Limit(shiftX[at], 2.35f * scale) * interior;
                    float sampleY = y + Limit(shiftY[at], 2.35f * scale) * interior;
                    pixels[at] = Sample(sampleX, sampleY, (int)Math.Round(Limit(relief[at], 13) * interior), original >> 24 & 255);
                }
            }

            var output = destination.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                for (int row = 0; row < bounds.Height; row++)
                    Marshal.Copy(pixels, row * bounds.Width, IntPtr.Add(output.Scan0, row * output.Stride), bounds.Width);
            }
            finally { destination.UnlockBits(output); }
        }

        private void Accumulate(Wave wave, Rectangle patch)
        {
            for (int y = wave.Bounds.Top; y < wave.Bounds.Bottom; y++)
            {
                float offsetY = y - wave.Center.Y;
                int at = (y - patch.Y) * patch.Width + wave.Bounds.X - patch.X;
                for (int x = wave.Bounds.Left; x < wave.Bounds.Right; x++, at++)
                {
                    float offsetX = x - wave.Center.X;
                    float along = (offsetX * wave.Cos + offsetY * wave.Sin) * wave.InverseLength;
                    float across = (offsetY * wave.Cos - offsetX * wave.Sin) * wave.InverseWidth;
                    float radius = along * along + across * across;
                    if (radius >= 1) continue;

                    // The falling shoulder and its shallow return lobe displace the source texture in opposite directions.
                    float envelope = 1 - radius;
                    float slope = envelope * envelope * (1 - 3.1f * radius) * wave.Strength;
                    float dx = (along * wave.Cos - across * wave.Sin) * slope;
                    float dy = (along * wave.Sin + across * wave.Cos) * slope;
                    shiftX[at] += dx * 5.5f * scale;
                    shiftY[at] += dy * 5.5f * scale;
                    relief[at] += (-dx * .4f - dy * .92f) * 49;
                }
            }
        }

        private float Interior(int x, int y)
        {
            float nearX = Math.Min(x, size.Width - 1 - x);
            float nearY = Math.Min(y, size.Height - 1 - y);
            float cornerX = Math.Max(0, corner - nearX), cornerY = Math.Max(0, corner - nearY);
            float edge = cornerX > 0 && cornerY > 0
                ? corner - (float)Math.Sqrt(cornerX * cornerX + cornerY * cornerY) : Math.Min(nearX, nearY);
            return Math.Min(1, Math.Max(0, (edge / scale - 3) / 5));
        }

        private int Sample(float x, float y, int glow, int alpha)
        {
            x = Math.Max(0, Math.Min(size.Width - 1.01f, x));
            y = Math.Max(0, Math.Min(size.Height - 1.01f, y));
            int left = (int)x, top = (int)y;
            float u = x - left, v = y - top;
            int start = top * size.Width + left;
            float a = (1 - u) * (1 - v), b = u * (1 - v), c = (1 - u) * v, d = u * v;
            int first = texture[start], second = texture[start + 1];
            int third = texture[start + size.Width], fourth = texture[start + size.Width + 1];
            int result = alpha << 24;
            for (int bits = 0; bits <= 16; bits += 8)
            {
                int channel = (int)(((first >> bits) & 255) * a + ((second >> bits) & 255) * b +
                    ((third >> bits) & 255) * c + ((fourth >> bits) & 255) * d + .5f);
                result |= Math.Max(0, Math.Min(alpha, channel + glow)) << bits;
            }
            return result;
        }

        private static float Limit(float value, float max) { return Math.Max(-max, Math.Min(max, value)); }

        private struct Wave
        {
            public PointF Center;
            public Rectangle Bounds;
            public float Cos, Sin, InverseLength, InverseWidth, Strength;

            public Wave(Ripple ripple, float scale, Size size)
            {
                Center = ripple.Center;
                Cos = ripple.Cos;
                Sin = ripple.Sin;
                float progress = ripple.Progress;
                float spread = 1 - (1 - progress) * (1 - progress);
                float length = (18 + 15 * spread) * scale;
                float width = (12 + 24 * spread) * scale;
                InverseLength = 1 / length;
                InverseWidth = 1 / width;
                Strength = ripple.Strength * (1 - progress) * (1 - progress);
                float x = (float)Math.Sqrt(length * length * Cos * Cos + width * width * Sin * Sin);
                float y = (float)Math.Sqrt(length * length * Sin * Sin + width * width * Cos * Cos);
                Bounds = Rectangle.Intersect(new Rectangle(Point.Empty, size), Rectangle.FromLTRB(
                    (int)Math.Floor(Center.X - x), (int)Math.Floor(Center.Y - y),
                    (int)Math.Ceiling(Center.X + x), (int)Math.Ceiling(Center.Y + y)));
            }
        }
    }
}
