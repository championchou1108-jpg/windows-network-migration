using System;
using System.Collections.Generic;
using System.Drawing;

namespace OpenAIProxyMonitor
{
    internal struct Ripple
    {
        public PointF Center;
        public double Age;
        public float Strength;
        public float Cos, Sin;
        public float DistanceBehind;
        public float Progress { get { return Math.Min(1, Math.Max((float)(Age / RippleTrail.Lifetime), DistanceBehind / RippleTrail.Length)); } }
    }

    internal sealed class RippleTrail
    {
        public const double Lifetime = .42;
        public const float Length = 104;
        public const int Capacity = 12;
        private readonly List<Ripple> ripples = new List<Ripple>(Capacity);
        private bool insideBefore;
        private PointF previous;
        private float remainder;

        public int Count { get { return ripples.Count; } }
        public bool Active { get { return Count > 0; } }
        public Ripple this[int index] { get { return ripples[index]; } }

        public bool Advance(PointF pointer, bool inside, double seconds, float scale)
        {
            seconds = Math.Max(0, Math.Min(Lifetime, seconds));
            bool changed = Active && seconds > 0;
            bool drawing = inside && insideBefore;
            float x = drawing ? pointer.X - previous.X : 0, y = drawing ? pointer.Y - previous.Y : 0;
            float distance = (float)Math.Sqrt(x * x + y * y);
            for (int i = ripples.Count - 1; i >= 0; i--)
            {
                var ripple = ripples[i];
                ripple.Age += seconds;
                ripple.DistanceBehind += distance / scale;
                if (ripple.Progress >= 1) ripples.RemoveAt(i);
                else ripples[i] = ripple;
            }

            if (!drawing)
            {
                insideBefore = inside;
                previous = pointer;
                remainder = 0;
                return changed;
            }

            if (distance == 0) return changed;

            float spacing = 16 * scale;
            float speed = distance / (float)Math.Max(.008, seconds) / scale;
            float strength = Math.Min(.82f, .43f + speed / 2600f);
            float start = spacing - remainder;
            start += Math.Max(0, (float)Math.Ceiling((distance - Length * scale - start) / spacing)) * spacing;
            // Keep the wake on the most recent part of the actual path, even when a mouse event spans the pane.
            for (float along = start; along <= distance; along += spacing)
            {
                float fraction = along / distance;
                if (ripples.Count == Capacity) ripples.RemoveAt(0);
                ripples.Add(new Ripple {
                    Center = new PointF(previous.X + x * fraction, previous.Y + y * fraction),
                    Age = seconds * (1 - fraction),
                    Strength = strength,
                    Cos = x / distance,
                    Sin = y / distance,
                    DistanceBehind = (distance - along) / scale
                });
                changed = true;
            }
            remainder = (remainder + distance) % spacing;
            previous = pointer;
            return changed;
        }

        public bool Clear()
        {
            bool changed = Active;
            ripples.Clear();
            insideBefore = false;
            remainder = 0;
            return changed;
        }
    }
}
