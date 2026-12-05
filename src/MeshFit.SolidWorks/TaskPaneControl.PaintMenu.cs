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
using MeshFit.Core.Geometry;
using MeshFit.Core.Selection;
using Region = MeshFit.Core.Selection.Region;

namespace MeshFit.SolidWorks
{
    /// <summary>Task pane: the right-click paint menu in the graphics area.</summary>
    internal sealed partial class TaskPaneControl
    {
        // ================================================================== right-click paint menu

        /// <summary>Right click in the graphics area while painting: everything for the brush, the region and the next step.</summary>
        internal void ShowPaintMenu(Point screen)
        {
            if (IsDisposed || !S.HasMesh) return;
            if (InvokeRequired) { BeginInvoke((Action)(() => ShowPaintMenu(screen))); return; }
            var m = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = true };
            var images = new List<Image>();
            // Dispose the menu and every icon made for it once it closes (no GDI build-up from repeated menus).
            m.Closed += (s, e) => Safe(() => BeginInvoke((Action)(() =>
            {
                m.Dispose();
                foreach (var img in images) img.Dispose();
            })));
            ToolStripMenuItem Item(ToolStripItemCollection into, string text, Action a, Cmd? icon = null, bool check = false, string tip = null)
            {
                var it = new ToolStripMenuItem(text) { Checked = check, ToolTipText = tip };
                if (icon.HasValue) { it.Image = CommandIcons.Render(icon.Value, 16, transparent: true); images.Add(it.Image); }
                if (a != null) it.Click += (s, e) => Safe(() => Guard(a));
                into.Add(it);
                return it;
            }
            var a = S.ActiveRegion;
            if (_boldFont == null) _boldFont = new Font(Font, FontStyle.Bold);
            m.Items.Add(new ToolStripLabel(a == null ? "No region" : $"{a.Name}  ({a.TriangleCount:N0} triangles)") { Font = _boldFont });
            // Clear Selection first and in bold: the most used way out of a selection.
            var clear = Item(m.Items, "Clear selection   (Esc / Delete)", () => Execute(Cmd.ClearRegion), Cmd.ClearRegion, false,
                "Unselect every triangle of the current selection (Undo restores it). Esc again: tool off, then hide colour maps, then region colours");
            clear.Font = _boldFont;
            clear.ForeColor = Color.DarkRed;
            clear.Enabled = S.WizardActive && S.WizardRegions.Count > 0 || a?.TriangleCount > 0;
            m.Items.Add(new ToolStripSeparator());

            // Paint tools and their settings
            foreach (var (tool, text, cmd) in new[]
            {
                (PaintTool.SmartFill, "Flood Fill", Cmd.ToolSmartFill), (PaintTool.Brush, "Paint Brush", Cmd.ToolBrush),
                (PaintTool.Rectangle, "Rectangle", Cmd.ToolRectangle), (PaintTool.Freehand, "Freehand", Cmd.ToolFreehand),
                (PaintTool.Fillet, "Fillet Band", Cmd.ToolFillet), (PaintTool.FillConnected, "Whole Shell", Cmd.ToolFillShell),
                (PaintTool.PickRegion, "Pick Region", Cmd.ToolPick),
            })
                Item(m.Items, text, () => UseTool(tool), cmd, S.Tool == tool);
            Item(m.Items, "Remove (unselect)", () => Execute(Cmd.ToggleMode), Cmd.ToggleMode, S.RemoveMode, "Tools unselect instead of paint (hold Shift for a temporary switch)");
            m.Items.Add(NumberItem("Brush Ø mm", _brushDiameter.Minimum, _brushDiameter.Maximum, 2, (decimal)(S.BrushRadius * 2000),
                v => { S.BrushRadius = (double)v / 2000; RefreshAll(); _addin.Redraw(); }, "Brush diameter (Ctrl/Shift + wheel in the view)"));
            m.Items.Add(NumberItem("Smart fill edge °", _smartAngle.Minimum, _smartAngle.Maximum, 1, (decimal)S.SmartAngleDeg,
                v => { S.SmartAngleDeg = (double)v; _smartAngle.Value = Clamp(v, _smartAngle); }, "Smart fill stops at edges sharper than this angle"));
            Item(m.Items, "Stop at fillets", () => { _stopAtFillets.Checked = !_stopAtFillets.Checked; }, null, S.StopAtFillets,
                "Smart fill and Fit + grow stop where a tangent fillet or blend starts");
            m.Items.Add(new ToolStripSeparator());

            // Selection
            Item(m.Items, "Undo", () => Execute(Cmd.Undo), Cmd.Undo).Enabled = S.Regions?.CanUndo == true;
            var sel = Item(m.Items, "Selection", null);
            Item(sel.DropDownItems, "Fill islands", () => Execute(Cmd.FillIslands), Cmd.FillIslands);
            Item(sel.DropDownItems, "Clean up paint", () => Execute(Cmd.CleanUp), Cmd.CleanUp);
            Item(sel.DropDownItems, "Grow edge", () => Execute(Cmd.GrowRing));
            Item(sel.DropDownItems, "Shrink edge", () => Execute(Cmd.ShrinkRing));
            Item(sel.DropDownItems, "Grow to fillets", () => Execute(Cmd.GrowToFillets), Cmd.GrowToFillets);
            Item(sel.DropDownItems, "Trim fillets", () => Execute(Cmd.TrimFillets), Cmd.TrimFillets);
            Item(sel.DropDownItems, "Optimize selection", () => Execute(Cmd.Optimize), Cmd.Optimize);

            // Regions
            var regs = Item(m.Items, "Regions", null);
            // The active region and its neighbours in the list; the full list is in the task pane.
            var all = S.Regions.Regions.ToList();
            int at = Math.Max(0, all.IndexOf(a));
            var shown = all.Skip(Math.Max(0, Math.Min(at - 15, all.Count - 30))).Take(30).ToList();
            foreach (var r in shown)
            {
                var rr = r;
                var it = Item(regs.DropDownItems, $"{r.Name}  ·  {(r.Fit?.Surface?.Kind.ToString() ?? "not fitted")}" +
                    (r.FeatureName != null ? "  ✔" : ""), () => { S.ActiveRegion = rr; S.RaiseChanged(); }, null, r == a);
                var b = new Bitmap(16, 16);
                using (var g = Graphics.FromImage(b)) g.Clear(Color.FromArgb(255, Color.FromArgb(r.Color)));
                it.Image = b;
                images.Add(b);
            }
            if (all.Count > shown.Count) Item(regs.DropDownItems, $"All {all.Count} regions…", () => Execute(Cmd.ShowRegions));
            regs.DropDownItems.Add(new ToolStripSeparator());
            Item(regs.DropDownItems, "New region", () => Execute(Cmd.NewRegion), Cmd.NewRegion);
            Item(regs.DropDownItems, "Rename…", RenameActive);
            Item(regs.DropDownItems, "Change colour…", () => { var r = S.ActiveRegion; if (r != null) ChangeColour(r); });
            Item(regs.DropDownItems, "Delete region", DeleteActiveRegion);
            Item(regs.DropDownItems, "Show region list", () => Execute(Cmd.ShowRegions));
            m.Items.Add(new ToolStripSeparator());

            // Fit and build
            var type = Item(m.Items, "Surface type", null);
            foreach (var req in (FitRequest[])Enum.GetValues(typeof(FitRequest)))
            {
                var rq = req;
                var it = Item(type.DropDownItems, rq.ToString(), () => { if (S.ActiveRegion != null) { S.ActiveRegion.Request = rq; S.RaiseChanged(); } }, null, a?.Request == rq);
                it.Image = ShapeIcons.Draw(rq); images.Add(it.Image);
            }
            Item(m.Items, "Extend To Similar (fit + grow)", () => Execute(Cmd.FitAndGrow), Cmd.FitAndGrow);
            var model = Item(m.Items, "Model", null, Cmd.SurfacePrimitives);
            Item(model.DropDownItems, "Surface Primitives…", () => Execute(Cmd.SurfacePrimitives), Cmd.SurfacePrimitives);
            Item(model.DropDownItems, "Extrusion Wizard…", () => Execute(Cmd.ExtrusionWizard), Cmd.ExtrusionWizard);
            Item(model.DropDownItems, "Revolution Wizard…", () => Execute(Cmd.RevolutionWizard), Cmd.RevolutionWizard);
            Item(model.DropDownItems, "Mesh Fit…", () => Execute(Cmd.MeshFitWizard), Cmd.MeshFitWizard);
            Item(model.DropDownItems, "Mesh Sketch…", () => Execute(Cmd.MeshSketch), Cmd.MeshSketch);
            Item(model.DropDownItems, "Reference Geometry (planes, axes)…", () => Execute(Cmd.ReferenceGeometry), Cmd.ReferenceGeometry);
            var create = Item(m.Items, "Quick create (active region)", null, Cmd.CreateSurface);
            Item(create.DropDownItems, "Fitted surface", () => Execute(Cmd.CreateSurface), Cmd.CreateSurface);
            Item(create.DropDownItems, "Reference plane / central axis", () => Execute(Cmd.CreateReference), Cmd.CreateReference, false,
                "Flat region → reference plane; cylinder or cone → its central axis; sphere → centre point");
            Item(create.DropDownItems, "Sketch + extruded surface", () => Execute(Cmd.CreateExtrude), Cmd.CreateExtrude);
            Item(create.DropDownItems, "Sketch + revolved surface", () => Execute(Cmd.CreateRevolve), Cmd.CreateRevolve);
            Item(m.Items, "Next feature", () => Execute(Cmd.NextFeature), Cmd.NextFeature);
            m.Items.Add(new ToolStripSeparator());
            Item(m.Items, "Region Groups…", () => Execute(Cmd.RegionGroups), Cmd.RegionGroups);
            Item(m.Items, "Stop painting (Esc)", () => SetTool(PaintTool.None), Cmd.ToolOff);
            m.Show(screen);
        }

        /// <summary>A menu row with a label and a number box (changes apply as you type or spin).</summary>
        private ToolStripItem NumberItem(string label, decimal min, decimal max, int decimals, decimal value, Action<decimal> changed, string tip)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Color.Transparent };
            row.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 5, 4, 0) });
            var n = new NumericUpDown { Minimum = min, Maximum = max, DecimalPlaces = decimals, Width = 70 };
            n.Value = Math.Max(min, Math.Min(max, Math.Round(value, decimals)));
            n.ValueChanged += (s, e) => Safe(() => changed(n.Value));
            row.Controls.Add(n);
            return new ToolStripControlHost(row) { ToolTipText = tip, AutoSize = true };
        }

        private void RenameActive()
        {
            var r = S.ActiveRegion;
            if (r == null) return;
            string name = Prompt("Rename region", "Name:", r.Name);
            if (string.IsNullOrWhiteSpace(name)) return;
            r.Name = name.Trim();
            S.RaiseChanged();
        }

        private string Prompt(string title, string label, string value)
        {
            using (var f = new Form
            {
                Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
                StartPosition = FormStartPosition.CenterScreen, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ShowInTaskbar = false, Font = Font, Padding = new Padding(8)
            })
            {
                var box = new TextBox { Text = value, Width = 220 };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
                var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill };
                flow.Controls.Add(new Label { Text = label, AutoSize = true });
                flow.Controls.Add(box);
                flow.Controls.Add(Row(ok, cancel));
                f.Controls.Add(flow);
                f.AcceptButton = ok; f.CancelButton = cancel;
                return f.ShowDialog(_addin.MainWindow) == DialogResult.OK ? box.Text : null;
            }
        }

        private void ShowSettings()
        {
            if (_settingsForm == null || _settingsForm.IsDisposed)
            {
                _settingsForm = new Form
                {
                    Text = "MeshFit settings", FormBorderStyle = FormBorderStyle.FixedToolWindow, ShowInTaskbar = false,
                    AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, StartPosition = FormStartPosition.CenterScreen,
                    Font = Font, Padding = new Padding(6)
                };
                _settingsBox.Text = "";
                _settingsForm.Controls.Add(_settingsBox);
                _settingsForm.FormClosing += (s, e) => Safe(() => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; _settingsForm.Hide(); } });
            }
            if (!_settingsForm.Visible) _settingsForm.Show(_addin.MainWindow);
            _settingsForm.Activate();
        }

        private void UseBodies() =>
            Run(() => { Report("Reading the facets of the SOLIDWORKS bodies", null); _addin.UseBodies(); return "Mesh taken from SOLIDWORKS bodies."; }, title: "Reading bodies");

        /// <summary>Analyse the region as an extrusion / revolution (worker thread), then build sketch + feature.</summary>
        private void CreateSketched(bool revolve, bool autoNext = true, Action<bool> finished = null, List<Region> regions = null,
                                    SwAddin.SketchPlaneChoice sketchOn = null, Vec3? direction = null)
        {
            if (regions == null ? !NeedRegion() : regions.Count == 0 || !NeedMesh()) { finished?.Invoke(false); return; }
            ApplyFitSettings();
            // Several regions (wizard input) make one feature: the first one owns it.
            var r = regions?[0] ?? S.ActiveRegion;
            var tris = regions == null ? S.Regions.TriangleListOf(r.Id) : regions.SelectMany(x => S.Regions.TriangleListOf(x.Id)).ToList();
            double tol = S.FitOptions.Tolerance, snap = (double)_snapDeg.Value, margin = S.ExtentMargin;
            var hint = r.Fit?.Surface;
            var mesh = S.Mesh;
            string key = ProfileKey(revolve, tris, direction);
            // The wizard previewed exactly this input: build what the user saw, without fitting again.
            bool previewed = regions != null && _previewProfile != null && _previewKey == key;
            SketchProfile prof = previewed ? _previewProfile : null;
            if (previewed) Guarded.Step("Creating the previewed profile: " + prof.Describe(1000, "mm"));
            Run(() =>
            {
                if (prof != null) return "Profile: " + prof.Describe(1000, "mm");
                Report(revolve ? "Finding the axis and the profile" : "Finding the extrusion direction and the profile", null);
                prof = revolve
                    ? (SketchProfile)SketchProfiles.Revolution(mesh, tris, tol, hint, 2, snap)
                    : SketchProfiles.Extrusion(mesh, tris, tol, margin, snap, direction);
                return "Profile: " + prof.Describe(1000, "mm");
            }, background: !previewed, title: revolve ? $"Revolve '{r.Name}'" : $"Extrude '{r.Name}'", failed: () => finished?.Invoke(false), then: () =>
            {
                string warn = null;
                if (prof is ExtrusionProfile ep && ep.DirectionResidual > Math.Sin(3 * Math.PI / 180))
                    warn = $"The surface normals vary {Math.Asin(Math.Min(1, ep.DirectionResidual)) * 180 / Math.PI:0.#}° from a single extrusion direction.";
                if (prof is RevolutionProfile rp && rp.AxisResidual > 5 * tol)
                    warn = $"The normals miss a common axis by {rp.AxisResidual * 1000:0.###} mm on average.";
                if (prof.MaxDeviation > 3 * tol)
                    warn = (warn == null ? "" : warn + "\n") + $"The lines-and-arcs profile deviates up to {prof.MaxDeviation * 1000:0.###} mm from the scan.";
                if (regions != null && !previewed)
                {
                    // Never commit a sketch nobody has seen: show it on the scan and ask (one dialog, warnings included).
                    _previewProfile = prof; _previewKey = key;
                    ShowProfilePreview(prof, sketchOn);
                    _addin.Redraw();
                    string q = "The profile sketch is shown on the scan (lines yellow, arcs blue, tangent joints green, corners orange).\n\n" +
                               ProfileReport(prof, tol) +
                               (warn != null ? "\n\n⚠ " + warn + "\nThe region may not be a simple " + (revolve ? "revolution." : "extrusion.") : "") +
                               "\n\nCreate this sketch and the " + (revolve ? "revolved" : "extruded") + " surface?";
                    if (MessageBox.Show(_addin.MainWindow, q, "MeshFit – " + (revolve ? "Revolution" : "Extrusion") + " Wizard", MessageBoxButtons.YesNo,
                            warn != null ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.Yes)
                    {
                        S.ClearSketchPreview();
                        S.RaiseChanged();
                        SetStatus("Not created.");
                        finished?.Invoke(false);
                        return;
                    }
                }
                else if (warn != null && previewed)
                {
                    // ✔ in the wizard after the preview: the user has seen this profile and its deviation. Asking again
                    // here only hid the question behind SOLIDWORKS (owned by the task pane), and nothing was created.
                    Guarded.Write("Creating despite: " + warn.Replace("\n", " "));
                    SetStatus("⚠ " + warn.Replace("\n", " "));
                }
                else if (warn != null && MessageBox.Show(_addin.MainWindow, warn + "\n\nThe region may not be a simple " + (revolve ? "revolution" : "extrusion") + ". Create it anyway?",
                        "MeshFit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) { finished?.Invoke(false); return; }
                bool ok = false;
                Run(() =>
                {
                    string msg;
                    using (_addin.KeepView())
                        msg = revolve ? _addin.CreateRevolvedSurface(r, (RevolutionProfile)prof, Report)
                                      : _addin.CreateExtrudedSurface(r, (ExtrusionProfile)prof, Report, sketchOn);
                    _result.Text = msg + Environment.NewLine + "Profile: " + prof.Describe(1000, "mm");
                    ok = r.FeatureName != null;
                    if (ok && regions != null) foreach (var x in regions) { x.FeatureName = r.FeatureName; x.SurfaceHidden = false; }
                    if (autoNext) AfterCreate();
                    if (regions != null && !S.WizardActive) { S.ClearSketchPreview(); S.RaiseChanged(); }   // the feature replaces the preview
                    return msg;
                }, title: revolve ? "Creating revolved surface" : "Creating extruded surface");
                finished?.Invoke(ok);
            });
        }
    }
}
