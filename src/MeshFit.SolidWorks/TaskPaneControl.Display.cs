using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MeshFit.Core.Analysis;
using MeshFit.Core.Fitting;
using MeshFit.Core.Selection;
using Region = MeshFit.Core.Selection.Region;

namespace MeshFit.SolidWorks
{
    /// <summary>Task pane: refreshing the controls, colour modes and the colour legend.</summary>
    internal sealed partial class TaskPaneControl
    {
        // ================================================================== refresh

        private bool _refreshQueued;

        /// <summary>
        /// Session changes come in bursts (every brush dab, every region of a segmentation): refresh once per
        /// message cycle instead of once per change.
        /// </summary>
        private void QueueRefreshAll()
        {
            if (_refreshQueued || !IsHandleCreated) return;
            _refreshQueued = true;
            BeginInvoke((Action)(() => { _refreshQueued = false; RefreshAll(); }));
        }

        private void RefreshAll()
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke((Action)RefreshAll); return; }
            _updating = true;
            try
            {
                _guide.Text = S.NextStep();
                UpdateLegendWindow();   // appears once the curvature analysis or the accuracy analyzer is ready
                var a = S.ActiveRegion;
                var comboItems = S.Regions?.Regions.ToList() ?? new List<Region>();
                if (!comboItems.SequenceEqual(_activeCombo.Items.Cast<Region>()))
                {
                    _activeCombo.BeginUpdate();
                    _activeCombo.Items.Clear();
                    foreach (var r in comboItems) _activeCombo.Items.Add(r);
                    _activeCombo.EndUpdate();
                }
                if (_activeCombo.SelectedItem != a) _activeCombo.SelectedItem = a;
                _activeCombo.Invalidate();
                _undo.Enabled = S.Regions?.CanUndo == true;
                _redo.Enabled = S.Regions?.CanRedo == true;
                _tips.SetToolTip(_undo, S.Regions?.UndoLabel != null ? "Undo: " + S.Regions.UndoLabel : "Nothing to undo");
                _tips.SetToolTip(_redo, S.Regions?.RedoLabel != null ? "Redo: " + S.Regions.RedoLabel : "Nothing to redo");
                foreach (var kv in _toolButtons) kv.Value.Checked = S.Tool == kv.Key;
                _addMode.Checked = !S.RemoveMode;
                _removeMode.Checked = S.RemoveMode;
                _removeMode.FlatAppearance.CheckedBackColor = Color.FromArgb(255, 170, 170);
                _brushDiameter.Value = Clamp((decimal)(S.BrushRadius * 2000), _brushDiameter);
                // The pages and the right-click menu change these too: the boxes always show the session's values.
                _smartAngle.Value = Clamp((decimal)S.SmartAngleDeg, _smartAngle);
                _blendRadius.Value = Clamp((decimal)(S.BlendRadius * 1000), _blendRadius);
                _meshInfo.Text = S.HasMesh ? S.MeshDescription : "No mesh loaded.";
                _showMesh.Checked = S.ShowMesh;
                foreach (var kv in _typeButtons) kv.Value.Checked = a != null && a.Request == kv.Key;
                int step = !S.HasMesh || a == null || a.TriangleCount == 0 ? 1 : a.Fit == null ? 2 : a.FeatureName == null ? 3 : 4;
                var hi = Color.FromArgb(255, 220, 120);
                _reverse.BackColor = S.HasMesh && step < 4 ? hi : SystemColors.Control;
                _stepNext.BackColor = step == 4 ? hi : SystemColors.Control;
                foreach (var b in new[] { _reverse, _stepNext }) b.UseVisualStyleBackColor = b.BackColor == SystemColors.Control;

                // Rebuild the list only when what it shows changed. Swatches are cached per colour and the bold font
                // is shared: creating fonts and bitmaps on every refresh leaks GDI handles, and SOLIDWORKS dies
                // when the process reaches the 10,000-handle limit.
                var regs = S.Regions?.Regions.ToList() ?? new List<Region>();
                string Row(Region r) => string.Join("|", r.Id, r.Name, r.Color, r.Fit?.Surface?.Kind.ToString() ?? r.Request.ToString(),
                    r.Fit != null ? (r.Fit.Stats.MaxAbs * 1000).ToString("0.###", CultureInfo.InvariantCulture) : "", StatusOf(r), r == a ? "*" : "");
                string signature = string.Join("\n", regs.Select(Row));
                if (signature != _regionsShown)
                {
                    _regionsShown = signature;
                    if (_boldFont == null) _boldFont = new Font(Font, FontStyle.Bold);
                    _regions.BeginUpdate();
                    _regions.Items.Clear();
                    foreach (var r in regs)
                    {
                        string key = r.Color.ToString("X6", CultureInfo.InvariantCulture);
                        if (!_swatches.Images.ContainsKey(key))
                        {
                            var bmp = new Bitmap(12, 12);
                            using (var g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(255, Color.FromArgb(r.Color)));
                            _swatches.Images.Add(key, bmp);
                        }
                        var it = new ListViewItem(r.Name, key) { Tag = r };
                        it.SubItems.Add(r.Fit?.Surface?.Kind.ToString() ?? (r.Request == FitRequest.Auto ? "" : "(" + r.Request + ")"));
                        it.SubItems.Add(r.Fit != null ? (r.Fit.Stats.MaxAbs * 1000).ToString("0.###", CultureInfo.InvariantCulture) : "");
                        it.SubItems.Add(StatusOf(r));
                        if (r == a) { it.Selected = true; it.Font = _boldFont; }
                        _regions.Items.Add(it);
                    }
                    _regions.EndUpdate();
                }
            }
            finally { _updating = false; }
        }

        private static string StatusOf(Region r)
        {
            if (r.FeatureName != null) return r.SurfaceHidden ? "hidden" : "surface";
            if (r.Fit != null) return "fitted";
            return r.TriangleCount > 0 ? $"{r.TriangleCount:N0}" : "empty";
        }

        private static decimal Clamp(decimal v, NumericUpDown n) => Math.Max(n.Minimum, Math.Min(n.Maximum, Math.Round(v, n.DecimalPlaces)));

        // ================================================================== colour modes

        internal enum ColorMode { Regions, Curvature, Accuracy, Zebra }
        private bool _modeSwitching;

        /// <summary>Sets task pane controls from the session without their handlers writing back.</summary>
        private void Silently(Action a)
        {
            bool was = _updating;
            _updating = true;
            try { a(); } finally { _updating = was; }
        }

        /// <summary>Changes display checkboxes without their handlers switching the colour mode.</summary>
        private void Quiet(Action a)
        {
            bool was = _modeSwitching;
            _modeSwitching = true;
            try { a(); } finally { _modeSwitching = was; }
        }

        /// <summary>
        /// Region colours, curvature map, zebra stripes and accuracy analyzer are exclusive: turning one on turns
        /// the others off. While a selection tool is active the region colours stay on, so the selection shows.
        /// </summary>
        internal void SetColorMode(ColorMode mode)
        {
            bool painting = S.Tool != PaintTool.None;
            Quiet(() =>
            {
                S.ShowCurvature = _showCurvature.Checked = mode == ColorMode.Curvature;
                S.ShowCadDeviation = _showCad.Checked = mode == ColorMode.Accuracy;
                S.ShowRegions = _showRegions.Checked = mode == ColorMode.Regions || painting;
                if (mode != ColorMode.Regions) S.ShowDeviation = _showDeviation.Checked = false;
            });
            if (S.ZebraOn != (mode == ColorMode.Zebra))
            {
                try { _addin.SetZebra(mode == ColorMode.Zebra); }
                catch (Exception ex) { SetStatus("Zebra: " + ex.Message); }
            }
            if (mode == ColorMode.Curvature && S.Curvature == null) SetStatus("The curvature analysis is still running; the map appears when it is ready.");
            if (mode == ColorMode.Accuracy && S.CadResult == null) SetStatus("Run the Accuracy Analyzer first (MeshFit tab → Accuracy Analyzer).");
            UpdateLegendVisibility();
            UpdateLegendWindow();
            S.RaiseChanged();
        }

        private ColorLegendWindow _legendWindow;
        private object _rangeSource;
        private double _rangeMin, _rangeMax;

        /// <summary>Shows the legend bar for the curvature map or the accuracy analyzer, or hides it.</summary>
        private void UpdateLegendWindow()
        {
            try
            {
                ColorLegendWindow.Kind kind;
                object source;
                if (S.ShowCurvature && S.Curvature != null) { kind = ColorLegendWindow.Kind.Curvature; source = S.Curvature; }
                else if (S.ShowCadDeviation && S.CadResult != null) { kind = ColorLegendWindow.Kind.Deviation; source = S.CadResult; }
                else { if (_legendWindow != null && _legendWindow.Visible) _legendWindow.Hide(); return; }

                double lo, hi;
                if (kind == ColorLegendWindow.Kind.Curvature) S.CurvatureRange(out lo, out hi); else S.CadRange(out lo, out hi);
                if (!ReferenceEquals(source, _rangeSource))
                {
                    // Full scale of the bar: the data (99th percentile) and the default range, whichever is wider.
                    _rangeSource = source;
                    if (kind == ColorLegendWindow.Kind.Curvature)
                    {
                        _rangeMin = 0;
                        _rangeMax = Math.Max(2 * hi, Percentile(S.Curvature.KMax, 0.99, abs: false));
                    }
                    else
                    {
                        double m = Math.Max(3 * S.FitOptions.Tolerance, Percentile(S.CadResult.Deviation, 0.99, abs: true));
                        _rangeMin = -m; _rangeMax = m;
                    }
                }
                double min = Math.Min(_rangeMin, lo), max = Math.Max(_rangeMax, hi);
                if (_legendWindow == null || _legendWindow.IsDisposed) _legendWindow = new ColorLegendWindow();
                bool curv = kind == ColorLegendWindow.Kind.Curvature;
                _legendWindow.ShowLegend(_addin.MainWindow, kind, min, max, lo, hi,
                    (a, b) => Safe(() =>
                    {
                        if (curv) { S.CurvatureLo = a; S.CurvatureHi = b; } else { S.CadLo = a; S.CadHi = b; }
                        S.RaiseChanged();
                    }),
                    () => Safe(() =>
                    {
                        if (curv) S.CurvatureLo = S.CurvatureHi = double.NaN; else S.CadLo = S.CadHi = double.NaN;
                        S.RaiseChanged();
                        UpdateLegendWindow();
                    }));
            }
            catch (Exception ex) { Guarded.Write("Legend window: " + ex.Message); }
        }

        private static double Percentile(float[] values, double p, bool abs)
        {
            if (values == null || values.Length == 0) return 0;
            int n = Math.Min(20000, values.Length);
            var sample = new List<double>(n);
            double step = (double)values.Length / n;
            for (int i = 0; i < n; i++)
            {
                float v = values[(int)(i * step)];
                if (!float.IsNaN(v) && !float.IsInfinity(v)) sample.Add(abs ? Math.Abs(v) : v);
            }
            if (sample.Count == 0) return 0;
            sample.Sort();
            return sample[Math.Min(sample.Count - 1, (int)(p * sample.Count))];
        }

        private void UpdateLegendVisibility()
        {
            bool v = S.ShowDeviation || (S.ShowCadDeviation && S.CadResult != null);
            _legend.Visible = v;
            _hoverReadout.Visible = v;
        }

        private void UpdateHoverReadout()
        {
            if (IsDisposed) return;
            if (S.ShowCadDeviation && S.CadResult != null)
            {
                _hoverReadout.Text = S.HoverCadDeviation.HasValue
                    ? $"At cursor: {S.HoverCadDeviation.Value * 1000:+0.000;-0.000;0.000} mm from the CAD bodies"
                    : "At cursor: not modelled (no body within the limit)";
                return;
            }
            if (!S.ShowDeviation) return;
            _hoverReadout.Text = S.HoverDeviation.HasValue
                ? $"At cursor: {S.HoverDeviation.Value * 1000:+0.000;-0.000;0.000} mm from '{S.HoverRegion?.Name}' ({S.HoverRegion?.Fit.Surface.Kind})"
                : "At cursor: not on a fitted region";
        }

        private void ShowResult(Region r)
        {
            var f = r?.Fit;
            if (f?.Surface == null) { _result.Text = r == null ? "" : $"{r.Name}: not fitted yet."; return; }
            var lines = new List<string>
            {
                f.Surface.Describe(1000, "mm"),
                $"Deviation: RMS {f.Stats.Rms * 1000:0.####} mm, max {f.Stats.MaxAbs * 1000:0.####} mm, 95% within {f.Stats.P95 * 1000:0.####} mm",
                $"{f.Stats.WithinTolerance:P1} of {f.Stats.PointCount:N0} points within ±{S.FitOptions.Tolerance * 1000:0.###} mm"
            };
            if (f.Constraints != null && f.Constraints.Count > 0) lines.Add("Clean geometry: " + string.Join("; ", f.Constraints));
            if (f.Warning != null) lines.Add("WARNING: " + f.Warning);
            if (f.Alternatives.Count > 1)
            {
                lines.Add("Candidates (RMS / max, mm):");
                foreach (var alt in f.Alternatives)
                    lines.Add($"  {alt.Surface.Kind,-9} {alt.Stats.Rms * 1000:0.####} / {alt.Stats.MaxAbs * 1000:0.####}");
            }
            _result.Text = string.Join(Environment.NewLine, lines);
        }

        // ================================================================== legend

        /// <summary>Colour bar for the deviation map, labelled in millimetres.</summary>
        private sealed class DeviationLegend : Control
        {
            private readonly Func<double> _tolMm;
            public DeviationLegend(Func<double> tolMm)
            {
                _tolMm = tolMm;
                DoubleBuffered = true;
                Margin = new Padding(0, 2, 0, 2);
            }

            protected override void OnPaint(PaintEventArgs e) => Guarded.Run("legend", () => PaintLegend(e));

            private void PaintLegend(PaintEventArgs e)
            {
                if (Width < 60 || Height < 16) return;
                var g = e.Graphics;
                double tol = _tolMm();
                int barW = Width - 50, x0 = 4, h = 12;
                var bar = new Rectangle(x0, 2, barW, h);
                using (var lg = new LinearGradientBrush(bar, Color.Blue, Color.Red, LinearGradientMode.Horizontal))
                {
                    lg.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.FromArgb(0, 0, 255), Color.FromArgb(0, 255, 0), Color.FromArgb(255, 0, 0) },
                        Positions = new[] { 0f, 0.5f, 1f }
                    };
                    g.FillRectangle(lg, bar);
                }
                g.DrawRectangle(Pens.Gray, bar);
                using (var mag = new SolidBrush(Color.Magenta)) g.FillRectangle(mag, x0 + barW + 6, 2, 12, h);
                using (var f = new Font("Segoe UI", 7.5f))
                {
                    string t = tol.ToString("0.###", CultureInfo.InvariantCulture);
                    g.DrawString($"−{t} mm", f, Brushes.Black, x0 - 2, h + 3);
                    var zero = g.MeasureString("0", f);
                    g.DrawString("0", f, Brushes.Black, x0 + barW / 2f - zero.Width / 2, h + 3);
                    var plus = $"+{t} mm";
                    var ps = g.MeasureString(plus, f);
                    g.DrawString(plus, f, Brushes.Black, x0 + barW - ps.Width + 2, h + 3);
                    g.DrawString($">±{t}", f, Brushes.Black, x0 + barW + 2, h + 3);
                }
            }
        }
    }
}
