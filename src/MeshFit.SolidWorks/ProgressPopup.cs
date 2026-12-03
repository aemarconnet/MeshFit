using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Small "MeshFit is working" window floating at the bottom of the SOLIDWORKS window while a job runs, so
    /// progress is visible even when the task pane is collapsed or closed. Created once and reused (no handle
    /// build-up); never takes the keyboard focus.
    /// </summary>
    internal sealed class ProgressPopup : Form
    {
        private readonly Label _title, _label;
        private readonly ProgressBar _bar;
        private readonly Font _bold;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

        public ProgressPopup(Action cancel)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(225, 235, 250);
            Font = new Font("Segoe UI", 9f);
            _bold = new Font(Font, FontStyle.Bold);
            ClientSize = new Size(420, 70);

            _title = new Label { Text = "MeshFit is working…", Font = _bold, AutoSize = false, Location = new Point(10, 6), Size = new Size(400, 18), ForeColor = Color.FromArgb(20, 60, 130) };
            _label = new Label { AutoSize = false, AutoEllipsis = true, Location = new Point(10, 25), Size = new Size(400, 18) };
            _bar = new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Location = new Point(10, 46), Size = new Size(290, 16) };
            var stop = new Button { Text = "Cancel (Esc)", Location = new Point(308, 42), Size = new Size(102, 24), ForeColor = Color.DarkRed, FlatStyle = FlatStyle.System };
            stop.Click += (s, e) => Guarded.Run("progress cancel", cancel);
            Controls.AddRange(new Control[] { _title, _label, _bar, stop });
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

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var p = new Pen(Color.SteelBlue, 2)) e.Graphics.DrawRectangle(p, 1, 1, ClientSize.Width - 2, ClientSize.Height - 2);
        }

        /// <summary>Exceptions in this window's messages must never reach SOLIDWORKS.</summary>
        protected override void WndProc(ref Message m)
        {
            var msg = m;
            Guarded.Run("progress window message", () => base.WndProc(ref msg));
            m = msg;
        }

        /// <summary>Shows the window centred near the bottom of the owner (the SOLIDWORKS main window).</summary>
        public void ShowOver(IWin32Window owner)
        {
            if (owner != null && GetWindowRect(owner.Handle, out var r) && r.Right - r.Left > Width)
                Location = new Point((r.Left + r.Right - Width) / 2, r.Bottom - Height - 70);
            if (!Visible)
            {
                if (owner != null && owner.Handle != Handle) Show(owner); else Show();
            }
            Refresh();
        }

        public void SetProgress(string text, double? fraction)
        {
            _label.Text = text;
            if (fraction.HasValue)
            {
                if (_bar.Style != ProgressBarStyle.Continuous) _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = Math.Max(0, Math.Min(100, (int)(fraction.Value * 100)));
            }
            else if (_bar.Style != ProgressBarStyle.Marquee) _bar.Style = ProgressBarStyle.Marquee;
            if (Visible) Refresh();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _bold.Dispose();
            base.Dispose(disposing);
        }
    }
}
