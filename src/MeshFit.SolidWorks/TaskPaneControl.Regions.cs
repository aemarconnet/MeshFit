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
    /// <summary>Task pane: region operations, the feature loop, PropertyManager entry points and the selection optimizer.</summary>
    internal sealed partial class TaskPaneControl
    {
        // ================================================================== region operations

        private void DeleteRegions()
        {
            var sel = Selected();
            if (sel.Count == 0) return;
            S.Regions.BeginStroke(sel.Count == 1 ? "Delete " + sel[0].Name : $"Delete {sel.Count} regions");
            foreach (var r in sel) S.Regions.RemoveRegion(r);
            S.Regions.EndStroke();
            S.ActiveRegion = S.Regions.Regions.FirstOrDefault();
            S.RaiseChanged();
            SetStatus("Deleted. Use Undo to bring it back.");
        }

        private void MergeRegions()
        {
            var sel = Selected();
            if (sel.Count < 2) { SetStatus("Select two or more regions (Ctrl+click) to merge."); return; }
            var target = sel[0];
            S.Regions.BeginStroke("Merge regions");
            foreach (var r in sel.Skip(1))
            {
                foreach (int t in S.Regions.TriangleListOf(r.Id)) S.Regions.Assign(t, target.Id);
                S.Regions.RemoveRegion(r);
            }
            S.Regions.EndStroke();
            target.Fit = null;
            S.ActiveRegion = target;
            S.RaiseChanged();
        }

        private void ChangeColour() => ChangeColour(Selected().FirstOrDefault());

        private void ChangeColour(Region r)
        {
            if (r == null) return;
            using (var dlg = new ColorDialog { Color = Color.FromArgb(255, Color.FromArgb(r.Color)), FullOpen = true })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                r.Color = dlg.Color.ToArgb() & 0xFFFFFF;
                S.RaiseChanged();
            }
        }

        private void AutoSegment()
        {
            if (!NeedMesh()) return;
            // Same background segmentation as the Region Groups page (Esc cancels; fillets split off when curvature is known).
            AutoSegmentRegions((double)_segAngle.Value, S.BlendRadius, (int)_segMin.Value, classify: false, resegment: false);
        }

        // ================================================================== feature loop

        /// <summary>Hide the finished surface, start a new region and go back to painting.</summary>
        private void NextFeature()
        {
            if (!NeedMesh()) return;
            var done = S.ActiveRegion;
            if (done != null && done.FeatureName != null && !done.SurfaceHidden)
                _addin.SetSurfacesHidden(new[] { done }, true);
            var r = S.NewRegion();
            SetTool(PaintTool.SmartFill);
            ShowSuggestion(null, null);
            SetStatus(done != null && done.TriangleCount > 0
                ? $"'{done.Name}' finished. Painting '{r.Name}' — click or drag on the next feature."
                : $"Painting '{r.Name}'.");
        }

        private void AfterCreate()
        {
            if (_autoNext.Checked) NextFeature();
        }

        // ================================================================== PropertyManager entry points

        internal void SetToolExternal(PaintTool t) => Guard(() => SetTool(t));

        // Settings changed on a PropertyManager page: set the session, keep the task pane's boxes in step, redraw
        // (brush circle) and refresh the pages, exactly like the right-click menu does.

        /// <summary>Brush diameter in metres.</summary>
        internal void SetBrushDiameter(double metres) => Guard(() =>
        {
            if (!(metres > 0)) return;
            S.BrushRadius = metres / 2;
            Silently(() => _brushDiameter.Value = Clamp((decimal)(metres * 1000), _brushDiameter));
            S.RaiseChanged();
            _addin.Redraw();
        });

        /// <summary>Flood Fill edge angle in degrees.</summary>
        internal void SetFloodAngle(double degrees) => Guard(() =>
        {
            if (!(degrees > 0)) return;
            S.SmartAngleDeg = degrees;
            Silently(() => _smartAngle.Value = Clamp((decimal)degrees, _smartAngle));
            S.RaiseChanged();
        });

        /// <summary>Fillet (blend) radius in metres.</summary>
        internal void SetBlendRadius(double metres) => Guard(() =>
        {
            if (!(metres > 0)) return;
            S.BlendRadius = metres;
            Silently(() => _blendRadius.Value = Clamp((decimal)(metres * 1000), _blendRadius));
            _addin.Suggestions?.Poke();
            S.RaiseChanged();
        });

        internal void SetTolerance(double metres)
        {
            var v = Clamp((decimal)(metres * 1000), _tolerance);
            if (_tolerance.Value != v) _tolerance.Value = v;
        }

        internal void DeleteActiveRegion() => Guard(() =>
        {
            var r = S.ActiveRegion;
            if (r == null) return;
            S.Regions.BeginStroke("Delete " + r.Name);
            S.Regions.RemoveRegion(r);
            S.Regions.EndStroke();
            S.ActiveRegion = S.Regions.Regions.FirstOrDefault();
            S.RaiseChanged();
            SetStatus("Deleted. Use Undo to bring it back.");
        });
        // ================================================================== selection optimizer

        /// <summary>Shows (or hides with null) the background suggestion.</summary>
        internal void ShowSuggestion(Region r, List<SelectionCandidate> cands)
        {
            _suggestion = cands;
            _suggestionRegion = r;
            bool show = r != null && cands != null && cands.Count > 0;
            _suggestText.Visible = _suggestApply.Visible = _suggestDismiss.Visible = show;
            if (!show) return;
            var best = cands[0];
            var painted = cands.FirstOrDefault(c => c.Description == "As painted");
            string delta = painted == null ? "" : $" ({painted.Triangles.Length:N0} → {best.Triangles.Length:N0} triangles)";
            _suggestText.Text = $"Suggestion for '{r.Name}': {best.Description}{delta}\n" +
                                $"{best.Fit.Surface.Describe(1000, "mm")}\n" +
                                $"RMS {best.Fit.Stats.Rms * 1000:0.###} mm, 95% within {best.Fit.Stats.P95 * 1000:0.###} mm" +
                                (painted != null ? $" (painted: RMS {painted.Fit.Stats.Rms * 1000:0.###}, 95% {painted.Fit.Stats.P95 * 1000:0.###} mm)" : "");
        }

        private void Optimize()
        {
            if (!NeedRegion()) return;
            ApplyFitSettings();
            var r = S.ActiveRegion;
            var owners = (int[])S.Regions.Owners.Clone();
            var opt = S.FitOptions.Clone();
            opt.Request = r.Request;
            var curvature = S.StopAtFillets ? S.Curvature : null;
            double blend = S.BlendRadius;
            List<SelectionCandidate> found = null;
            Run(() =>
            {
                found = SelectionOptimizer.Explore(S.Mesh, owners, r.Id, opt, Token, curvature, blend,
                    new Progress<string>(msg => Safe(() => Report(msg, null))));
                return $"Optimizer tried {found.Count} selections for '{r.Name}'.";
            }, background: true, title: $"Optimizing selection '{r.Name}'", then: () =>
            {
                if (found == null || found.Count == 0) return;
                using (var dlg = new CandidateDialog(found, S.FitOptions.Tolerance))
                    if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Chosen != null)
                    {
                        S.ApplyCandidate(r, dlg.Chosen);
                        ShowResult(r);
                        SetStatus($"Applied: {dlg.Chosen.Description}. Undo reverts it.");
                    }
            });
        }

        /// <summary>Lists optimizer candidates (best first) for the user to pick from.</summary>
        private sealed class CandidateDialog : Form
        {
            public SelectionCandidate Chosen { get; private set; }

            public CandidateDialog(List<SelectionCandidate> cands, double tol)
            {
                Text = "MeshFit – selection alternatives";
                Width = 640; Height = 340;
                StartPosition = FormStartPosition.CenterParent;
                Font = new Font("Segoe UI", 8.25f);
                var tips = new ToolTip();
                var lv = new ListView { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, MultiSelect = false };
                lv.Columns.Add("Selection", 210); lv.Columns.Add("Type", 70); lv.Columns.Add("Triangles", 70);
                lv.Columns.Add("RMS mm", 60); lv.Columns.Add("95% mm", 60); lv.Columns.Add("Max mm", 60); lv.Columns.Add("OK", 40);
                foreach (var c in cands)
                {
                    var it = new ListViewItem(c.Description) { Tag = c };
                    it.SubItems.Add(c.Fit.Surface.Kind.ToString());
                    it.SubItems.Add(c.Triangles.Length.ToString("N0", CultureInfo.InvariantCulture));
                    it.SubItems.Add((c.Fit.Stats.Rms * 1000).ToString("0.###", CultureInfo.InvariantCulture));
                    it.SubItems.Add((c.Fit.Stats.P95 * 1000).ToString("0.###", CultureInfo.InvariantCulture));
                    it.SubItems.Add((c.Fit.Stats.MaxAbs * 1000).ToString("0.###", CultureInfo.InvariantCulture));
                    it.SubItems.Add(c.Valid ? "✓" : "");
                    if (!c.Valid) it.ForeColor = SystemColors.GrayText;
                    lv.Items.Add(it);
                }
                if (lv.Items.Count > 0) lv.Items[0].Selected = true;
                tips.SetToolTip(lv, $"Ranked: largest selection whose 95% deviation is within ±{tol * 1000:0.###} mm first; ✓ = meets tolerance");
                var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(4) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
                var apply = new Button { Text = "Apply selected", AutoSize = true };
                tips.SetToolTip(apply, "Replace the region's triangles with the selected alternative (undoable)");
                tips.SetToolTip(cancel, "Keep the current selection");
                apply.Click += (s, e) => Safe(() =>
                {
                    Chosen = lv.SelectedItems.Count > 0 ? (SelectionCandidate)lv.SelectedItems[0].Tag : null;
                    DialogResult = DialogResult.OK;
                });
                lv.DoubleClick += (s, e) => Safe(() => apply.PerformClick());
                bottom.Controls.Add(cancel); bottom.Controls.Add(apply);
                Controls.Add(lv); Controls.Add(bottom);
                AcceptButton = apply; CancelButton = cancel;
            }
        }
    }
}
