using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Vertical colour legend floating at the right edge of the SOLIDWORKS window for the curvature map and the
    /// accuracy analyzer. Two handles set the coloured range; values outside it are clipped to grey (ISO clipping).
    /// Created once and reused; never takes the keyboard focus.
    /// </summary>
    internal sealed class ColorLegendWindow : Form
    {
        internal enum Kind { Curvature, Deviation }

        private Kind _kind;
        private double _min, _max, _lo, _hi;
        private Action<double, double> _apply;
        private Action _reset;
        private int _drag;   // 0 none, 1 low handle, 2 high handle
        private readonly Font _font, _bold;
        private readonly Button _resetButton;
        private const int BarX = 14, BarW = 22, BarTop = 46, HandleW = 12;
        private int BarBottom => ClientSize.Height - 40;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

        public ColorLegendWindow()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(245, 247, 250);
            DoubleBuffered = true;
            ClientSize = new Size(150, 380);
            _font = new Font("Segoe UI", 8f);
            _bold = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _resetButton = new Button { Text = "Reset range", Location = new Point(10, ClientSize.Height - 32), Size = new Size(130, 24), FlatStyle = FlatStyle.System };
            _resetButton.Click += (s, e) => Guarded.Run("legend reset", () => _reset?.Invoke());
            Controls.Add(_resetButton);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 /* WS_EX_NOACTIVATE */ | 0x00000080 /* WS_EX_TOOLWINDOW */;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            var msg = m;
            Guarded.Run("legend window message", () => base.WndProc(ref msg));
            m = msg;
        }

        /// <summary>Shows (or updates) the legend. <paramref name="min"/>…<paramref name="max"/> is the bar's full scale.</summary>
        public void ShowLegend(IWin32Window owner, Kind kind, double min, double max, double lo, double hi,
                               Action<double, double> apply, Action reset)
        {
            _kind = kind; _min = min; _max = Math.Max(max, min + 1e-12);
            _lo = Math.Max(_min, Math.Min(_max, lo)); _hi = Math.Max(_lo, Math.Min(_max, hi));
            _apply = apply; _reset = reset;
            if (!Visible)
            {
                // Right edge of the SOLIDWORKS window, below the CommandManager.
                if (owner != null && GetWindowRect(owner.Handle, out var r) && r.Right - r.Left > 400)
                    Location = new Point(r.Right - Width - 60, r.Top + 190);
                if (owner != null) Show(owner); else Show();
            }
            Invalidate();
        }

        private int Y(double v) => (int)Math.Round(BarBottom - (v - _min) / (_max - _min) * (BarBottom - BarTop));
        private double V(int y) => _min + (BarBottom - Math.Max(BarTop, Math.Min(BarBottom, y))) / (double)(BarBottom - BarTop) * (_max - _min);

        private string Fmt(double v)
        {
            var inv = CultureInfo.InvariantCulture;
            if (_kind == Kind.Deviation) return (v * 1000).ToString("+0.###;-0.###;0", inv) + " mm";
            // Curvature 1/m shown as the radius it means.
            return v <= 1e-9 ? "flat" : "R " + (1000 / v).ToString(v > 100 ? "0.##" : "0.#", inv) + " mm";
        }

        protected override void OnPaint(PaintEventArgs e) => Guarded.Run("legend paint", () => PaintLegend(e.Graphics));

        private void PaintLegend(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var border = new Pen(Color.SteelBlue, 2)) g.DrawRectangle(border, 1, 1, ClientSize.Width - 2, ClientSize.Height - 2);
            g.DrawString(_kind == Kind.Curvature ? "Curvature map" : "Accuracy (scan − CAD)", _bold, Brushes.Black, 8, 6);
            g.DrawString("Drag the ▶ handles to clip", _font, Brushes.DimGray, 8, 24);

            int yHi = Y(_hi), yLo = Y(_lo);
            // Clipped parts of the scale in grey; the coloured range in between.
            g.FillRectangle(Brushes.LightGray, BarX, BarTop, BarW, Math.Max(0, yHi - BarTop));
            g.FillRectangle(Brushes.LightGray, BarX, yLo, BarW, Math.Max(0, BarBottom - yLo));
            if (yLo - yHi >= 2)
            {
                var rect = new Rectangle(BarX, yHi, BarW, yLo - yHi);
                using (var lg = new LinearGradientBrush(new Point(0, yLo + 1), new Point(0, yHi - 1), Color.Blue, Color.Red))
                {
                    lg.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { ColorScale.At(0), ColorScale.At(0.25), ColorScale.At(0.5), ColorScale.At(0.75), ColorScale.At(1) },
                        Positions = new[] { 0f, 0.25f, 0.5f, 0.75f, 1f }
                    };
                    g.FillRectangle(lg, rect);
                }
            }
            g.DrawRectangle(Pens.Gray, BarX, BarTop, BarW, BarBottom - BarTop);

            // Full-scale end labels, then the two handles with their values.
            g.DrawString(Fmt(_max), _font, Brushes.DimGray, BarX + BarW + 16, BarTop - 7);
            g.DrawString(Fmt(_min), _font, Brushes.DimGray, BarX + BarW + 16, BarBottom - 7);
            DrawHandle(g, yHi, Fmt(_hi));
            DrawHandle(g, yLo, Fmt(_lo));
            if (_kind == Kind.Deviation && _min < 0 && _max > 0)
            {
                int y0 = Y(0);
                g.DrawLine(Pens.Black, BarX - 3, y0, BarX, y0);
            }
        }

        private void DrawHandle(Graphics g, int y, string text)
        {
            int x = BarX + BarW + 1;
            var tri = new[] { new Point(x, y), new Point(x + HandleW, y - 6), new Point(x + HandleW, y + 6) };
            g.FillPolygon(Brushes.Black, tri);
            var sz = g.MeasureString(text, _bold);
            var box = new RectangleF(x + HandleW + 2, y - sz.Height / 2, sz.Width + 2, sz.Height);
            g.FillRectangle(Brushes.White, box);
            g.DrawString(text, _bold, Brushes.Black, box.X + 1, box.Y);
        }

        protected override void OnMouseDown(MouseEventArgs e) => Guarded.Run("legend mouse", () =>
        {
            if (e.Button != MouseButtons.Left || e.X > ClientSize.Width - 4) return;
            int dHi = Math.Abs(e.Y - Y(_hi)), dLo = Math.Abs(e.Y - Y(_lo));
            if (Math.Min(dHi, dLo) > 14) return;
            _drag = dHi <= dLo ? 2 : 1;
            Capture = true;
        });

        protected override void OnMouseMove(MouseEventArgs e) => Guarded.Run("legend mouse", () =>
        {
            Cursor = _drag != 0 || Math.Min(Math.Abs(e.Y - Y(_hi)), Math.Abs(e.Y - Y(_lo))) <= 14 ? Cursors.SizeNS : Cursors.Default;
            if (_drag == 0) return;
            double v = V(e.Y);
            if (_drag == 2) _hi = Math.Max(v, _lo + (_max - _min) * 0.005);
            else _lo = Math.Min(v, _hi - (_max - _min) * 0.005);
            Invalidate();
        });

        protected override void OnMouseUp(MouseEventArgs e) => Guarded.Run("legend mouse", () =>
        {
            if (_drag == 0) return;
            _drag = 0;
            Capture = false;
            _apply?.Invoke(_lo, _hi);   // recolour once, on release (cheap on huge scans)
        });

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _font.Dispose(); _bold.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
