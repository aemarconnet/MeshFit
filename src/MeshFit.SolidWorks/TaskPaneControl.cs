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
    /// <summary>
    /// MeshFit task pane. A fixed header holds what is used constantly (guidance, undo/redo, tools,
    /// add/remove mode); the scrolling body holds the mesh, region list, fitting, surfaces and settings.
    /// </summary>
    internal sealed partial class TaskPaneControl : UserControl
    {
        private const int W = 290;
        private readonly SwAddin _addin;
        private Session S => _addin.Session;
        private readonly HoverTips _tips = new HoverTips();

        // header
        private Label _guide;
        private ComboBox _activeCombo;
        private TabControl _tabs;
        private Button _cancel;
        private FlowLayoutPanel _progressPanel;
        private Label _progressLabel;
        private ProgressBar _progressBar;
        private readonly System.Diagnostics.Stopwatch _progressClock = new System.Diagnostics.Stopwatch();
        private string _progressStage;
        private double? _progressFraction;
        private PositionDialog _positionDialog;
        private Button _reverse, _stepNext;
        private GroupBox _settingsBox;
        private Form _settingsForm;
        private CheckBox _autoNext;
        private NumericUpDown _snapDeg;
        private TextBox _accuracyText;
        private System.Threading.CancellationTokenSource _cts;
        private Button _undo, _redo;
        private readonly Dictionary<PaintTool, CheckBox> _toolButtons = new Dictionary<PaintTool, CheckBox>();
        private CheckBox _addMode, _removeMode;
        private NumericUpDown _brushDiameter, _smartAngle, _blendRadius, _featureScale;
        private CheckBox _stopAtFillets, _showCurvature, _suggestOn, _showCad;
        private NumericUpDown _cornerAngle, _cadMaxDist;
        private TextBox _analysisText;
        private Button _filletSketch;
        private Label _suggestText;
        private Button _suggestApply, _suggestDismiss;
        private List<SelectionCandidate> _suggestion;
        private Region _suggestionRegion;

        // body
        private ComboBox _units;
        private readonly Dictionary<FitRequest, CheckBox> _typeButtons = new Dictionary<FitRequest, CheckBox>();
        private Label _meshInfo, _status, _hoverReadout;
        private CheckBox _showMesh, _showRegions, _activeOnly, _rejectOutliers, _showPreview, _showDeviation;
        private ListView _regions;
        private ImageList _swatches;
        private NumericUpDown _segAngle, _segMin, _tolerance, _margin, _ctrlU, _ctrlV, _smoothExp, _islandLimit;
        private TextBox _result;
        private DeviationLegend _legend;
        private bool _busy, _updating;
        private string _regionsShown;
        private Font _boldFont;

        private static readonly (FitRequest req, string tip)[] TypeTips =
        {
            (FitRequest.Auto, "Auto: try every type and keep the simplest one within tolerance"),
            (FitRequest.Plane, "Plane: flat face"),
            (FitRequest.Sphere, "Sphere: constant radius in every direction"),
            (FitRequest.Cylinder, "Cylinder: straight axis, constant radius (roll-overs, hems, tubes)"),
            (FitRequest.Cone, "Cone: straight axis, radius changing linearly (draft, flared features)"),
            (FitRequest.Torus, "Torus: radius swept around a circle (curved tubes, wheel-arch lips)"),
            (FitRequest.Freeform, "Freeform: B-spline surface for doubly curved skins"),
        };

        private static readonly (string name, double scale)[] Units =
            { ("mm", 0.001), ("cm", 0.01), ("m", 1.0), ("in", 0.0254) };

        public TaskPaneControl(SwAddin addin)
        {
            _addin = addin;
            Font = new Font("Segoe UI", 8.25f);
            BuildUi();
            S.Changed += () =>
            {
                if (IsDisposed) return;
                QueueRefreshAll();
                if (InvokeRequired) BeginInvoke((Action)(() => _addin.Suggestions?.Poke())); else _addin.Suggestions?.Poke();
            };
            _addin.BrushResized += () => { if (!IsDisposed) RefreshAll(); };
            _addin.Suggestions.Suggested += ShowSuggestion;
            _addin.Suggestions.RunningChanged += running =>
            {
                if (IsDisposed) return;
                if (running) ShowSuggestion(null, null);
                SetStatus(running ? "Exploring alternative selections in the background…" : _status.Text.StartsWith("Exploring") ? "Ready." : _status.Text);
            };
            S.HoverChanged += UpdateHoverReadout;
            S.Status += SetStatus;
            Guarded.Reported += SetStatus;
            StartEscWatcher();
            RefreshAll();
        }

        // ================================================================== layout

        private void BuildUi()
        {
            var header = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(3, 3, 3, 1),
                BackColor = SystemColors.ControlLight
            };
            _tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(6, 3) };
            Controls.Add(_tabs);
            Controls.Add(header); // added last = docked first (top)

            // ---- header: what is needed on every tab -------------------------------------
            _guide = new Label
            {
                AutoSize = true, MaximumSize = new Size(W - 6, 0), Padding = new Padding(3),
                BackColor = Color.FromArgb(255, 248, 205), BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 0, 0, 3)
            };
            header.Controls.Add(_guide);

            // Main entry: Region Groups mode (Auto Segment + region editing), then the modeling wizards on the ribbon.
            _reverse = Btn("Region Groups…", () => Execute(Cmd.RegionGroups),
                "Region Groups mode: Auto Segment the scan into regions and fix them. Then build features with Surface Primitives, the wizards or Mesh Sketch on the MeshFit tab");
            _reverse.Font = new Font(Font, FontStyle.Bold);
            _stepNext = Btn("Next ▶", () => Execute(Cmd.NextFeature), "Finish this region (hide its surface) and start the next feature");
            header.Controls.Add(Row(_reverse, _stepNext, Btn("Settings…", () => Execute(Cmd.Settings), "Selection, fitting, clean-geometry and freeform settings")));

            _undo = Btn("↶ Undo", () => Execute(Cmd.Undo), "Undo the last paint step (also region delete/merge)");
            _redo = Btn("↷ Redo", () => Execute(Cmd.Redo), "Redo");
            _activeCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120, DrawMode = DrawMode.OwnerDrawFixed };
            _activeCombo.DrawItem += (s, e) => Safe(() =>
            {
                e.DrawBackground();
                if (e.Index < 0) return;
                var r = (Region)_activeCombo.Items[e.Index];
                using (var b = new SolidBrush(Color.FromArgb(255, Color.FromArgb(r.Color)))) e.Graphics.FillRectangle(b, e.Bounds.X + 2, e.Bounds.Y + 2, 10, e.Bounds.Height - 4);
                TextRenderer.DrawText(e.Graphics, $"{r.Name} ({r.TriangleCount:N0})", e.Font, new Point(e.Bounds.X + 15, e.Bounds.Y + 1), e.ForeColor);
            });
            _activeCombo.SelectedIndexChanged += (s, e) => Safe(() =>
            {
                if (_updating || _activeCombo.SelectedItem == null) return;
                S.ActiveRegion = (Region)_activeCombo.SelectedItem;
                S.RaiseChanged();
            });
            _tips.SetToolTip(_activeCombo, "Active region: the region the tools paint into and the commands act on");
            _cancel = Btn("✖ Cancel (Esc)", CancelWork, "Abort the running operation (same as pressing Esc)");
            _cancel.ForeColor = Color.DarkRed;
            header.Controls.Add(Row(_undo, _redo, _activeCombo));

            // Clear Selection: big, red and always in view (also Esc / Delete in the graphics area).
            var clearSel = Btn("Clear selection  (Esc)", () => Execute(Cmd.ClearRegion),
                "Unselect every triangle of the current selection (Undo restores it).\nEsc again: selection tool off → hide curvature / accuracy colours → hide region colours.");
            clearSel.Font = new Font(Font, FontStyle.Bold);
            clearSel.ForeColor = Color.DarkRed;
            clearSel.Image = CommandIcons.Render(Cmd.ClearRegion, 16, transparent: true);
            clearSel.TextImageRelation = TextImageRelation.ImageBeforeText;
            clearSel.MinimumSize = new Size(W - 12, 26);
            header.Controls.Add(clearSel);

            // Progress strip: task, step, % and elapsed time, with Cancel (Esc). Shown only while working.
            _progressPanel = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Visible = false,
                BackColor = Color.FromArgb(225, 235, 250), Padding = new Padding(3), Margin = new Padding(0, 2, 0, 2)
            };
            _progressLabel = new Label { AutoSize = true, MaximumSize = new Size(W - 14, 0), Font = new Font(Font, FontStyle.Bold) };
            _progressBar = new ProgressBar { Width = W - 120, Height = 14, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30 };
            _tips.SetToolTip(_progressBar, "Progress of the running task (moving bar = step of unknown length)");
            _progressPanel.Controls.Add(_progressLabel);
            _progressPanel.Controls.Add(Row(_progressBar, _cancel));
            header.Controls.Add(_progressPanel);

            var tools = new[]
            {
                (PaintTool.None, "Off", "No selection mode: SOLIDWORKS works normally (Esc)."),
                (PaintTool.SmartFill, "Flood", "Flood Fill: click or drag; fills smooth areas up to edges sharper than the angle (and fillets when 'Stop at fillets' is on)."),
                (PaintTool.Brush, "Brush", "Paint Brush: drag to paint inside the circle. Ctrl+click paints a straight line from the last painted point (view direction), blending the brush size. Ctrl/Shift + wheel resizes."),
                (PaintTool.Rectangle, "Rect", "Rectangle: drag a box to select the visible triangles inside it."),
                (PaintTool.Freehand, "Lasso", "Freehand: drag an outline to select the visible triangles inside it."),
                (PaintTool.Fillet, "Fillet", "Fillet Band: click a fillet or blend (constant or variable radius) to select the whole band, detected from curvature."),
                (PaintTool.PickRegion, "Pick", "Pick Region: click a region to make it active (or add it to the open wizard)."),
            };
            var toolRow = Row();
            foreach (var (tool, text, tip) in tools)
            {
                var b = Toggle(text, tip);
                b.Click += (s, e) => Safe(() => Guard(() => UseTool(tool)));
                _toolButtons[tool] = b;
                toolRow.Controls.Add(b);
            }

            _addMode = Toggle("+ Add", "Tools add triangles to the active region.");
            _removeMode = Toggle("− Remove", "Tools unselect triangles (hold Shift for a temporary switch).");
            _addMode.Click += (s, e) => Safe(() => Execute(Cmd.ModeAdd));
            _removeMode.Click += (s, e) => Safe(() => Execute(Cmd.ModeRemove));
            _brushDiameter = Num(0.01m, 100000, 20, 2, "Brush diameter in mm. Ctrl or Shift + mouse wheel in the graphics area resizes it.");
            _brushDiameter.ValueChanged += (s, e) => Safe(() => { if (!_updating) { S.BrushRadius = (double)_brushDiameter.Value / 2000; _addin.Redraw(); } });
            _smartAngle = Num(0.5m, 90, (decimal)S.SmartAngleDeg, 1, "Smart fill stops at edges sharper than this angle (degrees). Lower = stricter.");
            _smartAngle.ValueChanged += (s, e) => Safe(() => { if (!_updating) S.SmartAngleDeg = (double)_smartAngle.Value; });
            _brushDiameter.Width = _smartAngle.Width = 52;
            var modeRow = Row(_addMode, _removeMode, Lbl("Ø mm"), _brushDiameter, Lbl("∠°"), _smartAngle);

            _legend = new DeviationLegend(() => (double)_tolerance.Value) { Width = W - 10, Height = 30, Visible = false };
            _tips.SetToolTip(_legend, "Deviation colours: blue = below the surface, green = on it, red = above, magenta = beyond ±tolerance, grey = not modelled");
            header.Controls.Add(_legend);
            _hoverReadout = new Label { AutoSize = true, Visible = false, Text = "Move the cursor over the mesh to read the deviation." };
            header.Controls.Add(_hoverReadout);
            _status = new Label { AutoSize = true, MaximumSize = new Size(W - 6, 0), Text = "Ready.", ForeColor = Color.DimGray };
            header.Controls.Add(_status);

            // ---- tab: Mesh -------------------------------------------------------------------
            var tMesh = Tab("Mesh", "Load, unload and position the scan; project files");
            var g1 = Group("Scan");
            _units = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 50 };
            foreach (var u in Units) _units.Items.Add(u.name);
            _units.SelectedIndex = 0;
            _tips.SetToolTip(_units, "Units the mesh file was saved in");
            g1.Add(Row(Btn("Load mesh file…", LoadMesh, "Load an STL/OBJ/PLY scan (drawn as an overlay)"), Lbl("units"), _units));
            g1.Add(Row(Btn("Use bodies in part", UseBodies,
                           "Use the selected mesh body (or all bodies of the part) as the mesh"),
                       Btn("Unload mesh", UnloadMesh, "Remove the mesh and its painted regions from MeshFit (offers to save the project first). SOLIDWORKS bodies are not touched.")));
            _meshInfo = new Label { AutoSize = true, MaximumSize = new Size(W - 24, 0) };
            g1.Add(_meshInfo);
            g1.Add(Row(Btn("Position mesh…", PositionMesh, "Move the mesh relative to the part origin: numeric, mate-like (planes/axes/points) or automatic"),
                       Btn("Zoom to mesh", () => _addin.ZoomToMesh(), "Zoom the view to fit the whole mesh")));
            _showMesh = Check("Mesh", true, v => { S.ShowMesh = v; S.RaiseChanged(); }, "Show the mesh overlay");
            _showRegions = Check("Paint", true, v =>
            {
                if (_modeSwitching) { S.ShowRegions = v; return; }
                if (!v && (S.Tool == PaintTool.SmartFill || S.Tool == PaintTool.Brush))
                {
                    // Flood Fill and Paint Brush always show the region colours.
                    BeginInvoke((Action)(() => Safe(() => _showRegions.Checked = true)));
                    SetStatus("Region colours stay on while Flood Fill or Paint Brush is active.");
                    return;
                }
                if (_modeSwitching) return;
                if (v) SetColorMode(ColorMode.Regions); else { S.ShowRegions = false; S.RaiseChanged(); }
            }, "Show painted regions (always on while Flood Fill or Paint Brush is active)");
            g1.Add(Row(Lbl("Show:"), _showMesh, _showRegions));
            tMesh.Add(g1.Box);

            var gp = Group("Project");
            gp.Add(Row(Btn("Save project…", SaveProject, "Save the painted regions, mesh reference and mesh position to a .meshfit file"),
                       Btn("Open project…", OpenProject, "Reopen a saved .meshfit project")));
            tMesh.Add(gp.Box);

            var gs = Group("Settings");
            _activeOnly = Check("Tools only affect the active region", true, v => S.ActiveRegionOnly = v,
                "Add never steals triangles from other regions; Remove only unselects the active region");
            gs.Add(_activeOnly);
            _autoNext = Check("After Create: hide the surface and start the next feature", true, v => { },
                "Completes the paint → fit → create loop automatically: the created surface is hidden and a new region is started with Smart fill");
            gs.Add(_autoNext);
            _snapDeg = Num(0, 10, 1, 1, "Extrusion directions and revolve axes within this angle (degrees) of X/Y/Z are snapped exactly onto the axis (0 = never)");
            gs.Add(Row(Lbl("Snap sketch directions to X/Y/Z within °"), _snapDeg));
            _islandLimit = Num(0, 1000000, S.AutoFillIslandLimit, 0, "After each Smart fill, enclosed unpainted islands up to this many triangles are filled automatically (0 = off)");
            _islandLimit.ValueChanged += (s, e) => Safe(() => S.AutoFillIslandLimit = (int)_islandLimit.Value);
            gs.Add(Row(Lbl("Auto-fill islands up to"), _islandLimit, Lbl("tris")));
            _margin = Num(0, 200, 10, 0, "How far created surfaces extend past the painted region (% of its size)");
            _rejectOutliers = Check("Reject outliers", true, v => S.FitOptions.RejectOutliers = v, "Ignore stray points when fitting analytic surfaces");
            gs.Add(Row(Lbl("Extend %"), _margin, _rejectOutliers));
            _ctrlU = Num(0, 200, 0, 0, "Freeform control points along u (0 = automatic)");
            _ctrlV = Num(0, 200, 0, 0, "Freeform control points along v (0 = automatic)");
            _smoothExp = Num(-14, -2, -10, 0, "Freeform smoothing 10^x. Higher (e.g. -8) = fairer, lower = closer to the scan");
            gs.Add(Row(Lbl("Freeform CP u"), _ctrlU, Lbl("v"), _ctrlV));
            gs.Add(Row(Lbl("Freeform smoothing 1e"), _smoothExp));
            _featureScale = Num(0, 1000, 0, 2, "Neighbourhood (mm) used to estimate curvature. Larger = less sensitive to scan noise, smaller = resolves tighter fillets. 0 = automatic (4× mesh edge length).");
            gs.Add(Row(Lbl("Curvature scale mm"), _featureScale,
                Btn("Recompute", () => { S.FeatureScale = (double)_featureScale.Value / 1000; _addin.ComputeCurvature(); }, "Recompute curvature with this scale")));
            gs.Add(Lbl("Clean geometry (within tolerance):"));
            gs.Add(Check("Snap directions to X/Y/Z and to other features", S.Idealize.SnapToAxes,
                v => S.Idealize.SnapToAxes = S.Idealize.SnapToFeatures = v,
                "Axes and normals within the snap angle of X/Y/Z or of an already fitted feature become exactly parallel/perpendicular"));
            gs.Add(Check("Coaxial / concentric and tangent fillets", S.Idealize.Tangency, v => S.Idealize.Tangency = v,
                "Share axes and centres with fitted features; make cylinders tangent to neighbouring planes"));
            gs.Add(Check("Round dimensions", S.Idealize.RoundDimensions, v => S.Idealize.RoundDimensions = v,
                "Round radii, angles and positions to the coarsest step (1, 0.5, 0.1 … mm) the scan still agrees with"));
            var snapIdeal = Num(0, 10, (decimal)S.Idealize.SnapAngleDeg, 1, "Directions within this angle (degrees) of an axis or a feature are snapped");
            snapIdeal.ValueChanged += (s2, e2) => Safe(() => S.Idealize.SnapAngleDeg = (double)snapIdeal.Value);
            gs.Add(Row(Lbl("Snap within °"), snapIdeal));
            _settingsBox = gs.Box;

            // ---- tab: Regions ----------------------------------------------------------------
            var tReg = Tab("Regions", "Region list and selection tools");
            _swatches = new ImageList { ImageSize = new Size(12, 12) };
            _regions = new ListView
            {
                View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true,
                LabelEdit = true, Width = W - 10, Height = 170, SmallImageList = _swatches
            };
            _regions.Columns.Add("Region", 92); _regions.Columns.Add("Type", 58);
            _regions.Columns.Add("Max dev mm", 66); _regions.Columns.Add("Status", 54);
            _tips.SetToolTip(_regions, "Click to activate, double-click to rename, Ctrl+click to multi-select, right-click for all region commands");
            _regions.SelectedIndexChanged += (s, e) => Safe(() =>
            {
                if (_updating || _regions.SelectedItems.Count == 0) return;
                S.ActiveRegion = (Region)_regions.SelectedItems[0].Tag;
                S.RaiseChanged();
            });
            _regions.AfterLabelEdit += (s, e) => Safe(() =>
            {
                if (e.Label == null) return;
                ((Region)_regions.Items[e.Item].Tag).Name = e.Label;
                BeginInvoke((Action)RefreshAll);
            });
            _regions.DoubleClick += (s, e) => Safe(() => _regions.SelectedItems.Cast<ListViewItem>().FirstOrDefault()?.BeginEdit());
            _regions.ContextMenuStrip = BuildRegionMenu();
            tReg.Add(toolRow);
            tReg.Add(modeRow);
            tReg.Add(_regions);
            tReg.Add(Row(Btn("New region", () => Execute(Cmd.NewRegion), "Start the next surface"),
                         Btn("Fill islands", () => Execute(Cmd.FillIslands), "Fill unpainted islands completely enclosed by the active region"),
                         Btn("Clean up", () => Execute(Cmd.CleanUp), "Remove stray specks, fill enclosed holes and smooth the jagged brush edge")));
            tReg.Add(Row(Btn("Grow ring", () => Execute(Cmd.GrowRing), "Add one ring of triangles around the region"),
                         Btn("Shrink ring", () => Execute(Cmd.ShrinkRing), "Remove the outer ring of triangles"),
                         Btn("Clear", () => Execute(Cmd.ClearRegion), "Unselect every triangle of the active region")));
            tReg.Add(Row(Btn("Optimize selection", () => Execute(Cmd.Optimize),
                             "Try growing, shrinking and trimming the selection (in parallel) and list the alternatives ranked by fit (Esc cancels)"),
                         Btn("Merge", MergeRegions, "Merge the selected regions into the first one"),
                         Btn("Delete", DeleteRegions, "Delete the selected regions (undoable)")));
            _segAngle = Num(1, 90, 20, 0, "Edge angle for automatic segmentation");
            _segMin = Num(1, 1000000, 200, 0, "Smallest patch kept by automatic segmentation");
            tReg.Add(Row(Btn("Auto segment", AutoSegment, "Split all unpainted triangles into smooth patches"), Lbl("∠°"), _segAngle, Lbl("min"), _segMin));

            // ---- tab: Fit ------------------------------------------------------------------
            var tFit = Tab("Fit", "Surface type, tolerance, fitting and suggestions");
            var typeRow = Row();
            foreach (var (req, tip) in TypeTips)
            {
                var b = Toggle(req == FitRequest.Freeform ? "Free" : req.ToString(), tip);
                b.Image = ShapeIcons.Draw(req);
                b.TextImageRelation = TextImageRelation.ImageAboveText;
                b.Font = new Font(Font.FontFamily, 7f);
                b.AutoSize = false;
                b.Size = new Size(37, 44);
                b.Click += (s2, e2) => Guard(() =>
                {
                    if (S.ActiveRegion == null) return;
                    S.ActiveRegion.Request = req;
                    RefreshAll();
                    SetStatus($"'{S.ActiveRegion.Name}' will be fitted as {(req == FitRequest.Auto ? "the simplest type within tolerance" : req.ToString())}. Click Fit + grow.");
                });
                _typeButtons[req] = b;
                typeRow.Controls.Add(b);
            }
            tFit.Add(typeRow);
            _tolerance = Num(0.001m, 100, 0.2m, 3, "Allowed deviation in mm. Drives Auto type choice, Grow and the deviation colours.");
            _tolerance.ValueChanged += (s, e) => Safe(() => { ApplyFitSettings(); _legend.Invalidate(); if (S.ShowDeviation || S.ShowCadDeviation) S.RaiseChanged(); });
            var fitGrow = Btn("Fit + grow", () => Execute(Cmd.FitAndGrow),
                "Fit the active region, extend it to every connected triangle within tolerance of the surface, refit; repeat until it stops growing (Esc cancels).");
            fitGrow.Font = new Font(Font, FontStyle.Bold);
            tFit.Add(Row(Lbl("Tol. mm"), _tolerance, fitGrow));
            tFit.Add(Row(Btn("Fit only", () => Execute(Cmd.Fit), "Fit without growing"),
                         Btn("Fit all", () => FitRegions(All()), "Fit every painted region (Esc cancels)"),
                         Btn("Grow to surface", GrowToSurface, "Add connected triangles within tolerance of the current fit")));
            _showPreview = Check("Preview surface", true, v => { S.ShowPreview = v; S.RaiseChanged(); }, "Draw iso-lines of the fitted surfaces");
            _showDeviation = Check("Deviation map", false, v => { S.ShowDeviation = v; UpdateLegendVisibility(); S.RaiseChanged(); },
                "Colour fitted regions by their distance to the surface (legend at the top)");
            tFit.Add(Row(_showPreview, _showDeviation));
            _result = new TextBox { Multiline = true, ReadOnly = true, Width = W - 10, Height = 110, ScrollBars = ScrollBars.Vertical };
            _tips.SetToolTip(_result, "Fit report of the active region (mm)");
            tFit.Add(_result);
            _suggestOn = Check("Suggest better selections in the background", true, v =>
            {
                _addin.Suggestions.Enabled = v;
                if (!v) { _addin.Suggestions.Cancel(); ShowSuggestion(null, null); } else _addin.Suggestions.Poke();
            }, "After you paint, MeshFit tries growing/shrinking/trimming the region and other surface types on spare CPU cores, and offers the best-fitting selection");
            tFit.Add(_suggestOn);
            _suggestText = new Label
            {
                AutoSize = true, MaximumSize = new Size(W - 14, 0), Visible = false, Padding = new Padding(3),
                BackColor = Color.FromArgb(220, 240, 220), BorderStyle = BorderStyle.FixedSingle
            };
            tFit.Add(_suggestText);
            _suggestApply = Btn("Apply suggestion", () => Execute(Cmd.ApplySuggestion), "Replace the region's selection with the suggested one (undoable)");
            _suggestDismiss = Btn("Dismiss", () => ShowSuggestion(null, null), "Ignore this suggestion");
            _suggestApply.Visible = _suggestDismiss.Visible = false;
            tFit.Add(Row(_suggestApply, _suggestDismiss));

            // ---- tab: Fillets ----------------------------------------------------------------
            var tFil = Tab("Fillets", "Adjacent fillet detection, fillet measurement and curves");
            var gf = Group("Adjacent fillets & blends");
            _stopAtFillets = Check("Stop at fillets", true, v => { S.StopAtFillets = v; _addin.Suggestions.Poke(); },
                "Smart fill, Fit + grow and the optimizer stop where a tangent fillet or blend starts");
            _blendRadius = Num(0.5m, 10000, (decimal)(S.BlendRadius * 1000), 1,
                "Blends tighter than this radius (mm) count as adjacent features. Use roughly 1.5× the largest fillet you want detected.");
            _blendRadius.ValueChanged += (s, e) => Safe(() => { if (_updating) return; S.BlendRadius = (double)_blendRadius.Value / 1000; if (S.ShowCurvature) S.RaiseChanged(); });
            gf.Add(Row(_stopAtFillets, Lbl("up to R mm"), _blendRadius));
            gf.Add(Row(Btn("Grow to fillets", () => Execute(Cmd.GrowToFillets), "Grow the active region over unpainted triangles until it reaches adjacent fillets or sharp edges"),
                       Btn("Trim fillets", () => Execute(Cmd.TrimFillets), "Remove the part of the active region that runs into adjacent fillets (tangent run-out)")));
            _showCurvature = Check("Curvature map", false, v =>
            {
                if (_modeSwitching) { S.ShowCurvature = v; return; }
                if (v) SetColorMode(ColorMode.Curvature); else { S.ShowCurvature = false; UpdateLegendWindow(); S.RaiseChanged(); }
            }, "Colour the mesh by curvature (legend with range handles on the right; outside the range = grey)");
            gf.Add(_showCurvature);
            tFil.Add(gf.Box);

            var gc = Group("Measure & export curves");
            _filletSketch = Btn("Fillet curves → 3D sketch", () => Execute(Cmd.FilletToSketch),
                "Create a 3D sketch with the measured fillet's spine (ball centre path) and both tangent lines");
            _filletSketch.Enabled = false;
            gc.Add(Row(Btn("Analyze fillet", () => Execute(Cmd.AnalyzeFillet),
                           "Measure the active region as a fillet band: cross-section circles along its length give a constant or variable radius"),
                       _filletSketch));
            _cornerAngle = Num(5, 180, 50, 0, "Boundary curves are split into separate splines where they turn sharper than this angle (degrees)");
            gc.Add(Row(Btn("Boundary → 3D sketch", () => Execute(Cmd.BoundaryToSketch),
                           "Create a 3D sketch with smooth splines along the active region's boundary (trim lines, fillet tangent lines)"),
                       Lbl("split °"), _cornerAngle));
            _analysisText = new TextBox { Multiline = true, ReadOnly = true, Width = W - 20, Height = 120, ScrollBars = ScrollBars.Vertical };
            _tips.SetToolTip(_analysisText, "Fillet measurement (mm)");
            gc.Add(_analysisText);
            tFil.Add(gc.Box);

            // ---- tab: Output -----------------------------------------------------------------
            var tOut = Tab("Output", "SOLIDWORKS surfaces, accuracy analyzer and export");
            var g4 = Group("SOLIDWORKS surfaces");
            g4.Add(Row(Btn("Create surface", () => Execute(Cmd.CreateSurface), "Create (or replace) the surface for the active region"),
                       Btn("Create all", () => CreateSurfaces(All()), "Create surfaces for every painted region")));
            g4.Add(Row(Btn("Extruded surface (sketch)", () => Execute(Cmd.CreateExtrude), "Sketch the active region's profile with lines and arcs and extrude it"),
                       Btn("Revolved surface (sketch)", () => Execute(Cmd.CreateRevolve), "Sketch the active region's profile with lines and arcs and revolve it")));
            g4.Add(Row(Btn("Reference plane / axis", () => Execute(Cmd.CreateReference),
                           "Flat region → reference plane; cylinder or cone → its central axis; sphere → centre point (core geometry to model from)"),
                       Btn("Reference Geometry…", () => Execute(Cmd.ReferenceGeometry), "Open the Reference Geometry wizard for several regions")));
            g4.Add(Row(Btn("Hide surfaces", () => Execute(Cmd.HideSurfaces), "Hide all surfaces created by MeshFit"),
                       Btn("Show surfaces", () => Execute(Cmd.ShowSurfaces), "Show all surfaces created by MeshFit"),
                       Btn("Export IGES…", ExportIges, "Write all fitted surfaces to an IGES file (mm)")));
            tOut.Add(g4.Box);

            var ga = Group("Accuracy analyzer (CAD vs scan)");
            _cadMaxDist = Num(0.01m, 1000, 1.0m, 2, "Scan farther than this (mm) from every body counts as 'not modelled' (grey) and is left out of the statistics");
            ga.Add(Row(Btn("Analyze bodies", () => Execute(Cmd.AnalyzeCad),
                           "Compare every visible surface/solid body in the part with the scan; the scan is coloured by deviation (Esc stops the exact refinement)"),
                       Lbl("ignore > mm"), _cadMaxDist));
            _showCad = Check("Show CAD deviation", false, v =>
            {
                if (_modeSwitching) { S.ShowCadDeviation = v; return; }
                if (v) SetColorMode(ColorMode.Accuracy); else { S.ShowCadDeviation = false; UpdateLegendVisibility(); UpdateLegendWindow(); S.RaiseChanged(); }
            }, "Colour the scan by its distance to the CAD bodies (legend with range handles on the right; outside the range or not modelled = grey)");
            ga.Add(Row(_showCad,
                       Btn("Zebra", () => Execute(Cmd.ToggleZebra), "Toggle SOLIDWORKS zebra stripes to judge surface continuity"),
                       Btn("Curvature", () => _addin.ToggleSwCurvature(), "Toggle SOLIDWORKS curvature display on the bodies")));
            _accuracyText = new TextBox { Multiline = true, ReadOnly = true, Width = W - 20, Height = 120, ScrollBars = ScrollBars.Vertical };
            _tips.SetToolTip(_accuracyText, "Accuracy analyzer report (mm)");
            ga.Add(_accuracyText);
            tOut.Add(ga.Box);

            var regPage = _tabs.TabPages[1];
            _tabs.TabPages.Remove(regPage);
            _tabs.TabPages.Insert(0, regPage);
            Guarded.Quiet("restoring the task pane tab", () => { _tabs.SelectedIndex = Math.Max(0, Math.Min(_tabs.TabCount - 1, LastTab)); });
            _tabs.SelectedIndexChanged += (s, e) => Safe(() => LastTab = _tabs.SelectedIndex);
        }

        private static int LastTab = 0;

        /// <summary>Tab page with a vertical, scroll-as-last-resort layout.</summary>
        private sealed class TabBuilder
        {
            public FlowLayoutPanel Panel;
            public void Add(Control c) => Panel.Controls.Add(c);
        }

        private TabBuilder Tab(string title, string tip)
        {
            var page = new TabPage(title) { AutoScroll = true, ToolTipText = tip, UseVisualStyleBackColor = true };
            _tabs.ShowToolTips = false;
            var panel = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = new Point(0, 0), Padding = new Padding(2)
            };
            page.Controls.Add(panel);
            _tabs.TabPages.Add(page);
            return new TabBuilder { Panel = panel };
        }

        private ContextMenuStrip BuildRegionMenu()
        {
            var m = new ContextMenuStrip();
            void Item(string text, Action a) => m.Items.Add(text, null, (s, e) => Guard(a));
            Item("Rename", () => _regions.SelectedItems.Cast<ListViewItem>().FirstOrDefault()?.BeginEdit());
            Item("Change colour…", ChangeColour);
            m.Items.Add(new ToolStripSeparator());
            Item("Fit + grow", () => Execute(Cmd.FitAndGrow));
            Item("Fit only", () => Execute(Cmd.Fit));
            Item("Grow to surface", GrowToSurface);
            m.Items.Add(new ToolStripSeparator());
            Item("Fill islands", () => Execute(Cmd.FillIslands));
            Item("Grow ring", () => Execute(Cmd.GrowRing));
            Item("Shrink ring", () => Execute(Cmd.ShrinkRing));
            Item("Clear (unselect all)", () => Execute(Cmd.ClearRegion));
            Item("Merge selected", MergeRegions);
            Item("Delete", DeleteRegions);
            m.Items.Add(new ToolStripSeparator());
            Item("Create surface", () => CreateSurfaces(Selected()));
            Item("Create reference plane / axis", () => CreateReference(Selected()));
            Item("Hide surface", () => SetStatus($"Hid {_addin.SetSurfacesHidden(Selected(), true)} surface(s)."));
            Item("Show surface", () => SetStatus($"Showed {_addin.SetSurfacesHidden(Selected(), false)} surface(s)."));
            return m;
        }

        private sealed class GroupBuilder
        {
            public GroupBox Box;
            public FlowLayoutPanel Panel;
            public void Add(Control c) => Panel.Controls.Add(c);
        }

        private static GroupBuilder Group(string title)
        {
            var box = new GroupBox { Text = title, Width = W - 10, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(4) };
            var panel = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
                Dock = DockStyle.Fill, MinimumSize = new Size(W - 22, 0)
            };
            box.Controls.Add(panel);
            return new GroupBuilder { Box = box, Panel = panel };
        }

        private static FlowLayoutPanel Row(params Control[] cs)
        {
            var p = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(W - 8, 0), Margin = new Padding(0) };
            p.Controls.AddRange(cs);
            return p;
        }

        private Button Btn(string text, Action a, string tip)
        {
            var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(1) };
            b.Click += (s, e) => Safe(() => Guard(a));
            _tips.SetToolTip(b, tip);
            return b;
        }

        private CheckBox Toggle(string text, string tip)
        {
            var c = new CheckBox
            {
                Text = text, Appearance = Appearance.Button, AutoSize = true, AutoCheck = false,
                FlatStyle = FlatStyle.Flat, Margin = new Padding(1), TextAlign = ContentAlignment.MiddleCenter
            };
            c.FlatAppearance.CheckedBackColor = Color.FromArgb(150, 200, 255);
            _tips.SetToolTip(c, tip);
            return c;
        }

        private static Label Lbl(string t) => new Label { Text = t, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };

        private NumericUpDown Num(decimal min, decimal max, decimal val, int decimals, string tip)
        {
            var n = new NumericUpDown
            {
                Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, val)), DecimalPlaces = decimals, Width = 58,
                Increment = decimals == 0 ? 1 : (decimal)Math.Pow(10, -Math.Min(decimals, 2))
            };
            _tips.SetToolTip(n, tip);
            return n;
        }

        private CheckBox Check(string text, bool value, Action<bool> changed, string tip)
        {
            var c = new CheckBox { Text = text, Checked = value, AutoSize = true };
            c.CheckedChanged += (s, e) => Safe(() => changed(c.Checked));
            _tips.SetToolTip(c, tip);
            return c;
        }
    }
}
