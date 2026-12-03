using System;
using System.Drawing;

namespace MeshFit.SolidWorks
{
    /// <summary>The colour scale shared by the curvature map, the accuracy analyzer and their legend bars.</summary>
    internal static class ColorScale
    {
        private static readonly Color[] Stops =
        {
            Color.FromArgb(0, 0, 255), Color.FromArgb(0, 200, 255), Color.FromArgb(0, 220, 0),
            Color.FromArgb(255, 230, 0), Color.FromArgb(255, 0, 0),
        };

        /// <summary>Blue (0) → cyan → green (0.5) → yellow → red (1).</summary>
        public static void At(double t, out byte r, out byte g, out byte b)
        {
            t = Math.Max(0, Math.Min(1, t)) * (Stops.Length - 1);
            int i = Math.Min(Stops.Length - 2, (int)t);
            double f = t - i;
            var a = Stops[i]; var c = Stops[i + 1];
            r = (byte)(a.R + (c.R - a.R) * f);
            g = (byte)(a.G + (c.G - a.G) * f);
            b = (byte)(a.B + (c.B - a.B) * f);
        }

        public static Color At(double t)
        {
            At(t, out byte r, out byte g, out byte b);
            return Color.FromArgb(r, g, b);
        }

        /// <summary>Colours inside [lo, hi]; outside it (ISO clipping) null.</summary>
        public static bool Clip(double v, double lo, double hi, out byte r, out byte g, out byte b)
        {
            if (double.IsNaN(v) || v < lo || v > hi) { r = g = b = 0; return false; }
            At((v - lo) / (hi - lo), out r, out g, out b);
            return true;
        }
    }
}
