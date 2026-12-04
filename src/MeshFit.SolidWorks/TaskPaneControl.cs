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
            _smartAngle.ValueChanged += (s, e) => Safe(() => S.SmartAngleDeg = (double)_smartAngle.Value);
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
            _blendRadius.ValueChanged += (s, e) => Safe(() => { S.BlendRadius = (double)_blendRadius.Value / 1000; if (S.ShowCurvature) S.RaiseChanged(); });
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

        // ================================================================== commands

        /// <summary>Entry point for buttons, the region menu and the SOLIDWORKS right-click menu.</summary>
        internal void Execute(Cmd c)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => Execute(c))); return; }
            Guard(() =>
            {
                switch (c)
                {
                    case Cmd.ToolBrush: UseTool(PaintTool.Brush); break;
                    case Cmd.ToolSmartFill: UseTool(PaintTool.SmartFill); break;
                    case Cmd.ToolFillShell: UseTool(PaintTool.FillConnected); break;
                    case Cmd.ToolPick: UseTool(PaintTool.PickRegion); break;
                    case Cmd.ToolOff: SetTool(PaintTool.None); break;
                    case Cmd.ModeAdd: S.RemoveMode = false; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.ModeRemove: S.RemoveMode = true; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.ToggleMode: S.RemoveMode = !S.RemoveMode; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.Undo:
                        if (S.Regions?.CanUndo == true) { string l = S.Regions.UndoLabel; S.Regions.Undo(); SetStatus("Undid: " + l); }
                        break;
                    case Cmd.Redo:
                        if (S.Regions?.CanRedo == true) { string l = S.Regions.RedoLabel; S.Regions.Redo(); SetStatus("Redid: " + l); }
                        break;
                    case Cmd.NewRegion:
                        if (!NeedMesh()) return;
                        var r = S.NewRegion();
                        if (S.Tool == PaintTool.None || S.Tool == PaintTool.PickRegion) SetTool(PaintTool.SmartFill);
                        SetStatus($"Painting '{r.Name}'.");
                        break;
                    case Cmd.FillIslands:
                        if (!NeedRegion()) return;
                        SetStatus($"Filled {S.FillIslands(S.ActiveRegion):N0} enclosed triangles.");
                        break;
                    case Cmd.GrowRing: if (NeedRegion()) S.Ring(S.ActiveRegion, true); break;
                    case Cmd.ShrinkRing: if (NeedRegion()) S.Ring(S.ActiveRegion, false); break;
                    case Cmd.ClearRegion: ClearSelection(); break;
                    case Cmd.CleanUp:
                        if (NeedRegion()) SetStatus($"Clean up changed {S.CleanUp(S.ActiveRegion):N0} triangles.");
                        break;
                    case Cmd.ToolFillet: UseTool(PaintTool.Fillet); break;
                    case Cmd.GrowToFillets:
                        if (NeedRegion()) SetStatus($"Added {S.GrowToFillets(S.ActiveRegion):N0} triangles up to the adjacent features.");
                        break;
                    case Cmd.TrimFillets:
                        if (NeedRegion()) SetStatus($"Removed {S.TrimFillets(S.ActiveRegion):N0} triangles running into fillets.");
                        break;
                    case Cmd.BoundaryToSketch:
                        if (NeedRegion()) SetStatus("Created " + _addin.RegionBoundaryToSketch(S.ActiveRegion, (double)_cornerAngle.Value));
                        break;
                    case Cmd.AnalyzeFillet:
                        if (!NeedRegion()) return;
                        var fa = S.AnalyzeFillet(S.ActiveRegion);
                        _analysisText.Text = $"{S.ActiveRegion.Name}:{Environment.NewLine}{fa.Report(1000, "mm")}";
                        _filletSketch.Enabled = fa.Stations.Count >= 2;
                        string headline = fa.IsConstant ? $"Constant fillet R {fa.MeanRadius * 1000:0.##} mm." : $"Variable fillet R {fa.MinRadius * 1000:0.##} → {fa.MaxRadius * 1000:0.##} mm.";
                        SetStatus(headline);
                        Guarded.Step("Measure Fillet: " + headline);
                        // The report used to land only in the (often hidden) Fillets tab: show it where it is seen.
                        var filletTab = _tabs.TabPages.Cast<TabPage>().FirstOrDefault(p => p.Text == "Fillets");
                        if (filletTab != null) _tabs.SelectedTab = filletTab;
                        string report = fa.Report(1000, "mm");
                        if (report.Length > 1500) report = report.Substring(0, 1500) + "\n…";
                        bool offer = fa.Stations.Count >= 2;
                        var answer = MessageBox.Show(_addin.MainWindow,
                            $"{S.ActiveRegion.Name}: {headline}\n\n{report}" +
                            (offer ? "\n\nCreate a 3D sketch with the fillet's spine and its two tangent lines?" :
                                     "\n\nToo few cross-sections for curves: select the fillet band with the Fillet Band tool first."),
                            "MeshFit – Measure Fillet", offer ? MessageBoxButtons.YesNo : MessageBoxButtons.OK, MessageBoxIcon.Information);
                        if (offer && answer == DialogResult.Yes) Execute(Cmd.FilletToSketch);
                        break;
                    case Cmd.FilletToSketch:
                        SetStatus("Created " + _addin.FilletToSketch(S.LastFilletRegion, S.LastFillet));
                        break;
                    case Cmd.AnalyzeCad:
                        ApplyFitSettings();
                        Run(() =>
                        {
                            var report = _addin.AnalyzeCad((double)_cadMaxDist.Value / 1000, Report);
                            _accuracyText.Text = report;
                            _showCad.Checked = true;
                            UpdateLegendVisibility();
                            return "Accuracy analysis done — hover over the scan to read deviations.";
                        }, title: "Accuracy analyzer");
                        break;
                    case Cmd.UnloadMesh: UnloadMesh(); break;
                    case Cmd.StepPaint:
                        if (!NeedMesh()) return;
                        S.EnsureRegion();
                        if (S.Tool == PaintTool.None || S.Tool == PaintTool.PickRegion) SetTool(PaintTool.SmartFill);
                        SetStatus($"Paint '{S.ActiveRegion.Name}' in the graphics area.");
                        break;
                    case Cmd.NextFeature: NextFeature(); break;
                    case Cmd.ReverseEngineer:
                    case Cmd.RegionGroups:
                        // Without a mesh, import one first and open the mode afterwards.
                        if (!S.HasMesh) { LoadMesh(() => _addin.ShowPage(_addin.RegionGroups)); break; }
                        _addin.ShowPage(_addin.RegionGroups);
                        break;
                    case Cmd.SurfacePrimitives: OpenWizard(WizardKind.Primitives); break;
                    case Cmd.ExtrusionWizard: OpenWizard(WizardKind.Extrusion); break;
                    case Cmd.RevolutionWizard: OpenWizard(WizardKind.Revolution); break;
                    case Cmd.MeshFitWizard: OpenWizard(WizardKind.MeshFit); break;
                    case Cmd.MeshSketch: if (NeedMesh()) _addin.ShowPage(_addin.MeshSketch); break;
                    case Cmd.ToolRectangle: UseTool(PaintTool.Rectangle); break;
                    case Cmd.ToolFreehand: UseTool(PaintTool.Freehand); break;
                    case Cmd.ShowRegions:
                        _addin.ShowTaskPane();
                        _tabs.SelectedIndex = 0;
                        break;
                    case Cmd.LoadMesh: LoadMesh(); break;
                    case Cmd.UseBodies: UseBodies(); break;
                    case Cmd.ExportIges: ExportIges(); break;
                    case Cmd.SaveProject: SaveProject(); break;
                    case Cmd.OpenProject: OpenProject(); break;
                    case Cmd.Settings: ShowSettings(); break;
                    case Cmd.FitAll: FitRegions(All()); break;
                    case Cmd.TypeAuto: case Cmd.TypePlane: case Cmd.TypeCylinder: case Cmd.TypeCone:
                    case Cmd.TypeSphere: case Cmd.TypeTorus: case Cmd.TypeFreeform:
                        if (!NeedRegion()) break;
                        S.ActiveRegion.Request = SwAddin.TypeOf(c).Value;
                        S.RaiseChanged();
                        SetStatus($"'{S.ActiveRegion.Name}' will be fitted as {(S.ActiveRegion.Request == FitRequest.Auto ? "the simplest type within tolerance" : S.ActiveRegion.Request.ToString())}. Click Fit + grow.");
                        break;
                    case Cmd.CreateExtrude: CreateSketched(revolve: false); break;
                    case Cmd.CreateRevolve: CreateSketched(revolve: true); break;
                    case Cmd.PositionMesh: PositionMesh(); break;
                    case Cmd.ToggleZebra:
                        if (S.ZebraOn) { _addin.SetZebra(false); SetStatus("Zebra stripes off."); }
                        else { SetColorMode(ColorMode.Zebra); SetStatus("Zebra stripes on (MeshFit colours off)."); }
                        break;
                    case Cmd.ToggleCurvatureMap: _showCurvature.Checked = !_showCurvature.Checked; break;
                    case Cmd.BrushBigger: S.BrushRadius *= 1.25; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.BrushSmaller: S.BrushRadius /= 1.25; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.Optimize: Optimize(); break;
                    case Cmd.ApplySuggestion:
                        if (_suggestion != null && _suggestion.Count > 0 && _suggestionRegion != null)
                        {
                            S.ApplyCandidate(_suggestionRegion, _suggestion[0]);
                            SetStatus($"Applied: {_suggestion[0].Description}. Undo reverts it.");
                            ShowSuggestion(null, null);
                            ShowResult(S.ActiveRegion);
                        }
                        break;
                    case Cmd.Fit: FitRegions(Active()); break;
                    case Cmd.FitAndGrow: FitAndGrow(); break;
                    case Cmd.CreateSurface: CreateSurfaces(Active()); break;
                    case Cmd.ReferenceGeometry: OpenWizard(WizardKind.Reference); break;
                    case Cmd.CreateReference: if (NeedRegion()) CreateReference(Active()); break;
                    case Cmd.ToggleRegionColors: _showRegions.Checked = !_showRegions.Checked; break;
                    case Cmd.HideSurfaces: SetStatus($"Hid {_addin.SetSurfacesHidden(S.Regions?.Regions ?? new List<Region>(), true)} surface(s)."); break;
                    case Cmd.ShowSurfaces: SetStatus($"Showed {_addin.SetSurfacesHidden(S.Regions?.Regions ?? new List<Region>(), false)} surface(s)."); break;
                }
            });
        }

        private void SetTool(PaintTool t)
        {
            if (t != PaintTool.None && !NeedMesh()) t = PaintTool.None;
            S.Tool = t;
            if (t != PaintTool.None)
            {
                _addin.AttachToActiveView();
                // Selecting without seeing the regions makes no sense: a selection tool turns the colours on.
                if (!S.ShowRegions) Quiet(() => { S.ShowRegions = true; _showRegions.Checked = true; });
            }
            else
            {
                _addin.CloseSelectionPanel();
                // Region colours only stayed on for selecting: with another colour mode active they go again.
                if (S.ShowCurvature || S.ShowCadDeviation || S.ZebraOn) Quiet(() => { S.ShowRegions = false; _showRegions.Checked = false; });
            }
            RefreshAll();
            _addin.Redraw();
        }

        /// <summary>A selection tool started by the user (ribbon, menus, task pane): also opens the settings panel.</summary>
        private void UseTool(PaintTool t)
        {
            SetTool(t);
            if (S.Tool != PaintTool.None) _addin.Post(_addin.ShowSelectionPanel);
        }

        // Settings the PropertyManager pages change through the task pane's controls (keeps both in step).
        internal bool StopAtFillets { set => _stopAtFillets.Checked = value; }
        internal bool ActiveOnly { set => _activeOnly.Checked = value; }
        internal bool RegionColors { set => _showRegions.Checked = value; }
        internal bool CurvatureMap { set => _showCurvature.Checked = value; }

        // ================================================================== helpers

        private void Guard(Action a)
        {
            if (_busy) { SetStatus("Busy — press Esc to cancel."); return; }
            try { a(); }
            catch (Exception ex) { Guarded.Write("Command failed: " + ex); SetStatus("Error: " + ex.Message); }
        }

        private static void Safe(Action a) => Guarded.Run("task pane", a);

        /// <summary>
        /// Every BeginInvoke callback (from worker threads, the PropertyManager, the view hook) runs inside this
        /// window's message handling: an exception escaping here would terminate SOLIDWORKS.
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            // Through Guarded.Run, which also catches access violations (corrupted-state exceptions).
            var msg = m;
            Guarded.Run("task pane message", () => base.WndProc(ref msg));
            m = msg;
        }

        /// <summary>Token of the running background job (cancelled by Esc / the Cancel button).</summary>
        private System.Threading.CancellationToken Token => _cts?.Token ?? System.Threading.CancellationToken.None;

        /// <summary>Runs work on a worker thread (pure computation only, no SOLIDWORKS calls) or inline.</summary>
        private void Run(Func<string> work, bool background = false, Action then = null, string title = null, Action failed = null)
        {
            if (title != null) Guarded.Step("Job: " + title);
            if (!background)
            {
                Cursor = Cursors.WaitCursor;
                if (title != null) BeginProgress(title);
                try { SetStatus(work()); }
                catch (OperationCanceledException) { SetStatus("Cancelled."); }
                catch (Exception ex) { SetStatus("Error: " + ex.Message); }
                finally { Cursor = Cursors.Default; if (title != null) EndProgress(); }
                return;
            }
            _busy = true;
            S.Busy = true;
            _cts = new System.Threading.CancellationTokenSource();
            var cts = _cts;
            BeginProgress(title ?? "Working");
            UseWaitCursor = true;
            SetStatus("Working… (Esc to cancel)");
            Task.Run(work, cts.Token).ContinueWith(t => BeginInvoke((Action)(() =>
            {
                _busy = false;
                S.Busy = false;
                _cts = null;
                EndProgress();
                UseWaitCursor = false;
                bool cancelled = t.IsCanceled || cts.IsCancellationRequested ||
                                 (t.IsFaulted && t.Exception.GetBaseException() is OperationCanceledException);
                Guarded.Step($"Job {(cancelled ? "cancelled" : t.IsFaulted ? "failed" : "done")}: {title ?? "work"}" +
                             (t.IsFaulted && !cancelled ? " — " + t.Exception.GetBaseException() : ""));
                SetStatus(cancelled ? "Cancelled — nothing was changed." :
                          t.IsFaulted ? "Error: " + t.Exception.GetBaseException().Message : t.Result);
                ShowResult(S.ActiveRegion);
                S.RaiseChanged();
                if (!t.IsFaulted && !cancelled) then?.Invoke(); else failed?.Invoke();
            })));
        }

        /// <summary>Cancel button: cancel the running job; otherwise end a stroke; otherwise leave the paint tool.</summary>
        internal void CancelWork()
        {
            if (CancelRunning()) return;
            if (S.Tool != PaintTool.None) SetTool(PaintTool.None);
        }

        /// <summary>Stops whatever is running (job, curvature analysis, stroke). False if nothing was.</summary>
        private bool CancelRunning()
        {
            // The background suggestion is invisible work: stop it silently and let Esc go on to its next step.
            if (_addin.Suggestions.Running) _addin.Suggestions.Cancel();
            if (_cts != null) { _cts.Cancel(); SetStatus("Cancelling…"); return true; }
            if (_addin.CancelCurvature()) { SetStatus("Curvature analysis cancelled."); return true; }
            if (S.IsStroking) { S.EndStroke(); _addin.Redraw(); return true; }
            return false;
        }

        /// <summary>
        /// Esc, one step per press: cancel what is running → clear the selection → selection tool off → hide the
        /// colour maps (curvature, accuracy, deviation) → hide the region colours. While a MeshFit PropertyManager
        /// page is open Esc belongs to SOLIDWORKS (it cancels the page), so only running work is stopped then.
        /// </summary>
        internal void OnEscape()
        {
            // This key press was already handled when SOLIDWORKS closed the Selection Tools panel with it.
            if (DateTime.UtcNow < _escHandledUntil) return;
            if (CancelRunning() || !S.HasMesh || _addin.OtherPageOpen) return;
            _lastEscStep = DateTime.UtcNow;
            _lastEscCleared = false;
            if (S.Tool != PaintTool.None && S.ActiveRegion?.TriangleCount > 0)
            {
                _lastEscCleared = true;
                ClearSelection(" Esc again turns the selection tool off.");
                return;
            }
            if (S.Tool != PaintTool.None)
            {
                SetTool(PaintTool.None);
                SetStatus("Esc: selection tool off." + (AnyColourMap ? " Esc again hides the colour maps." : S.ShowRegions ? " Esc again hides the region colours." : ""));
                return;
            }
            if (AnyColourMap)
            {
                _showCurvature.Checked = false;   // the checkboxes update the session and redraw
                _showCad.Checked = false;
                _showDeviation.Checked = false;
                S.ShowCurvature = S.ShowCadDeviation = S.ShowDeviation = false;
                if (S.ZebraOn) { Guarded.Quiet("turning zebra stripes off", () => { _addin.SetZebra(false); }); }
                UpdateLegendWindow();
                UpdateLegendVisibility();
                S.RaiseChanged();
                SetStatus("Esc: curvature / accuracy colours hidden." + (S.ShowRegions ? " Esc again hides the region colours." : ""));
                return;
            }
            if (S.ShowRegions)
            {
                _showRegions.Checked = false;
                S.ShowRegions = false;
                S.RaiseChanged();
                SetStatus("Esc: region colours hidden. 'Region Colors' on the MeshFit tab shows them again.");
            }
        }

        private DateTime _escHandledUntil, _lastEscStep;
        private bool _lastEscCleared;

        /// <summary>
        /// SOLIDWORKS closed the Selection Tools panel because Esc was pressed. The key watcher may have handled
        /// the same press already (or will see it next): do the Esc step exactly once. When that step cleared the
        /// selection, the panel comes back and the tool stays on; otherwise the tool ends.
        /// </summary>
        internal void SelectionPanelEscaped()
        {
            var now = DateTime.UtcNow;
            bool cleared;
            if ((now - _lastEscStep).TotalSeconds < 0.6) cleared = _lastEscCleared;   // watcher was first
            else
            {
                _escHandledUntil = now.AddSeconds(0.6);                               // watcher must skip this press
                cleared = S.Tool != PaintTool.None && S.ActiveRegion?.TriangleCount > 0;
                if (cleared) ClearSelection(" Esc again turns the selection tool off.");
            }
            if (cleared) _addin.Post(_addin.ShowSelectionPanel);
            else
            {
                SetTool(PaintTool.None);
                SetStatus("Esc: selection tool off." + (AnyColourMap ? " Esc again hides the colour maps." : S.ShowRegions ? " Esc again hides the region colours." : ""));
            }
        }

        private bool AnyColourMap => S.ShowCurvature || S.ShowCadDeviation || S.ShowDeviation || S.ZebraOn;

        /// <summary>Clear Selection: the open wizard's region list, otherwise the active region's triangles (undoable).</summary>
        private void ClearSelection(string more = "")
        {
            if (S.WizardActive && S.WizardRegions.Count > 0)
            {
                S.WizardRegions.Clear();
                S.ClearSketchPreview();
                S.RaiseChanged();
                SetStatus("Selection cleared: no region in the wizard." + more);
                return;
            }
            if (!NeedRegion()) return;
            var r = S.ActiveRegion;
            int n = r.TriangleCount;
            S.ClearRegion(r);
            S.RaiseChanged();
            SetStatus($"Selection cleared: '{r.Name}' ({n:N0} triangles). Undo restores it." + more);
        }

        /// <summary>Shows the progress strip for a task.</summary>
        private void BeginProgress(string title)
        {
            _progressStage = title;
            _progressFraction = null;
            _progressClock.Restart();
            _cancel.Visible = true;
            _progressPanel.Visible = true;
            UpdateProgressDisplay();
            _progressPanel.Refresh();
        }

        private void EndProgress()
        {
            _progressClock.Stop();
            _progressPanel.Visible = false;
            _cancel.Visible = false;
            _lastBarText = null;
            try { _popup?.Hide(); } catch (Exception ex) { Guarded.Write("Progress window hide: " + ex.Message); }
            _addin.StatusBar(_status.Text);
        }

        private ProgressPopup _popup;
        private string _lastBarText;

        /// <summary>
        /// Mirrors the progress outside the task pane, which may be collapsed: the SOLIDWORKS status bar at once,
        /// and after half a second a small floating window at the bottom of the SOLIDWORKS window.
        /// </summary>
        private void ShowProgressOutside(string text)
        {
            string bar = $"{_progressStage}  —  {(_progressFraction.HasValue ? $"{_progressFraction.Value:P0}, " : "")}{(int)_progressClock.Elapsed.TotalSeconds} s  (Esc cancels)";
            if (bar != _lastBarText) { _lastBarText = bar; _addin.StatusBar("working: " + bar); }
            if (_progressClock.Elapsed.TotalSeconds < 0.5) return;
            try
            {
                if (_popup == null || _popup.IsDisposed) _popup = new ProgressPopup(() => CancelWork());
                _popup.SetProgress(text, _progressFraction);
                if (!_popup.Visible) _popup.ShowOver(_addin.MainWindow);
            }
            catch (Exception ex) { Guarded.Write("Progress window: " + ex.Message); }
        }

        /// <summary>Thread-safe progress report: current step and completed fraction (null = unknown).</summary>
        internal void Report(string stage, double? fraction)
        {
            _progressStage = stage ?? _progressStage;
            _progressFraction = fraction;
            if (InvokeRequired) { BeginInvoke((Action)UpdateProgressDisplay); return; }
            UpdateProgressDisplay();
            _progressPanel.Refresh(); // paints even while the UI thread is busy with SOLIDWORKS calls
        }

        private void UpdateProgressDisplay()
        {
            if (!_progressPanel.Visible) return;
            double secs = _progressClock.Elapsed.TotalSeconds;
            var f = _progressFraction;
            _progressLabel.Text = f.HasValue ? $"{_progressStage}  —  {f.Value:P0}, {secs:0.0} s" : $"{_progressStage}  —  {secs:0.0} s";
            if (f.HasValue)
            {
                if (_progressBar.Style != ProgressBarStyle.Continuous) _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = Math.Max(0, Math.Min(100, (int)(f.Value * 100)));
            }
            else if (_progressBar.Style != ProgressBarStyle.Marquee) _progressBar.Style = ProgressBarStyle.Marquee;
            ShowProgressOutside(_progressLabel.Text);
        }

        private bool _escWasDown;

        private void StartEscWatcher()
        {
            var timer = new Timer { Interval = 80 };
            timer.Tick += (s, e) => Safe(() =>
            {
                if (_progressPanel.Visible) UpdateProgressDisplay();
                bool down = EscKey.IsDown();
                if (down && !_escWasDown) OnEscape();
                _escWasDown = down;
            });
            timer.Start();
            Disposed += (s, e) => Safe(() => { timer.Dispose(); _popup?.Dispose(); _legendWindow?.Dispose(); });
        }

        private void SetStatus(string msg)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke((Action)(() => SetStatus(msg))); return; }
            _status.Text = msg;
            _addin.StatusBar(msg);
        }

        private bool NeedMesh()
        {
            if (S.HasMesh) return true;
            SetStatus("Load a mesh first (MeshFit tab → Load Mesh).");
            return false;
        }

        private bool NeedRegion()
        {
            if (!NeedMesh()) return false;
            if (S.ActiveRegion?.TriangleCount > 0) return true;
            SetStatus("The active region is empty — paint it first.");
            return false;
        }

        private List<Region> Active() => S.ActiveRegion == null ? new List<Region>() : new List<Region> { S.ActiveRegion };
        private List<Region> All() => S.Regions?.Regions.Where(r => r.TriangleCount > 0).ToList() ?? new List<Region>();
        private List<Region> Selected()
        {
            var sel = _regions.SelectedItems.Cast<ListViewItem>().Select(i => (Region)i.Tag).ToList();
            return sel.Count > 0 ? sel : Active();
        }

        private void ApplyFitSettings()
        {
            var o = S.FitOptions;
            o.Tolerance = (double)_tolerance.Value / 1000;
            o.Freeform.ControlPointsU = (int)_ctrlU.Value;
            o.Freeform.ControlPointsV = (int)_ctrlV.Value;
            o.Freeform.Smoothing = Math.Pow(10, (double)_smoothExp.Value);
            S.ExtentMargin = (double)_margin.Value / 100;
            o.Freeform.Margin = S.ExtentMargin;
        }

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
            var created = PaintTools.AutoSegment(S.Regions, (double)_segAngle.Value, (int)_segMin.Value);
            SetStatus($"Auto segmentation created {created.Count} regions (Undo removes them).");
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
                                    SwAddin.SketchPlaneChoice sketchOn = null)
        {
            if (regions == null ? !NeedRegion() : regions.Count == 0 || !NeedMesh()) { finished?.Invoke(false); return; }
            ApplyFitSettings();
            // Several regions (wizard input) make one feature: the first one owns it.
            var r = regions?[0] ?? S.ActiveRegion;
            var tris = regions == null ? S.Regions.TriangleListOf(r.Id) : regions.SelectMany(x => S.Regions.TriangleListOf(x.Id)).ToList();
            double tol = S.FitOptions.Tolerance, snap = (double)_snapDeg.Value, margin = S.ExtentMargin;
            var hint = r.Fit?.Surface;
            var mesh = S.Mesh;
            string key = ProfileKey(revolve, tris);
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
                    : SketchProfiles.Extrusion(mesh, tris, tol, margin, snap);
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
                    if (MessageBox.Show(this, q, "MeshFit – " + (revolve ? "Revolution" : "Extrusion") + " Wizard", MessageBoxButtons.YesNo,
                            warn != null ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.Yes)
                    {
                        S.ClearSketchPreview();
                        S.RaiseChanged();
                        SetStatus("Not created.");
                        finished?.Invoke(false);
                        return;
                    }
                }
                else if (warn != null && MessageBox.Show(this, warn + "\n\nThe region may not be a simple " + (revolve ? "revolution" : "extrusion") + ". Create it anyway?",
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

        // ================================================================== mesh

        private void UnloadMesh()
        {
            if (!S.HasMesh) { SetStatus("No mesh is loaded."); return; }
            if (S.Regions.Regions.Any(r => r.TriangleCount > 0))
            {
                var a = MessageBox.Show(this, "Save the painted regions as a project before unloading the mesh?",
                    "MeshFit – unload mesh", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (a == DialogResult.Cancel) return;
                if (a == DialogResult.Yes) { SaveProject(); if (!_lastSaveOk) return; }
            }
            _positionDialog?.Close();
            _addin.UnloadMesh();
            ShowSuggestion(null, null);
            SetStatus("Mesh unloaded. SOLIDWORKS bodies and created surfaces are unchanged.");
        }

        private void PositionMesh()
        {
            if (!NeedMesh()) return;
            if (_positionDialog == null || _positionDialog.IsDisposed)
            {
                _positionDialog = new PositionDialog(_addin);
                _positionDialog.Show(_addin.MainWindow);
            }
            else _positionDialog.Activate();
        }

        // ================================================================== fitting

        private void FitRegions(List<Region> regions) => FitRegions(regions, null);

        /// <summary>
        /// Fits regions on a worker thread. Everything the fits need is copied first (triangles, options, the other
        /// fitted surfaces) and the results are applied on the UI thread, so painting or the overlay can never see
        /// half-updated state. Esc cancels; regions fitted so far keep their result.
        /// </summary>
        private void FitRegions(List<Region> regions, Action then, bool classifyOnly = false)
        {
            if (!NeedMesh()) return;
            regions = regions.Where(r => r.TriangleCount > 0).ToList();
            if (regions.Count == 0) { SetStatus("Paint a region first."); return; }
            ApplyFitSettings();
            var mesh = S.Mesh;
            var jobs = regions.Select(r => (region: r, tris: S.Regions.TriangleListOf(r.Id), request: r.Request)).ToList();
            var options = S.FitOptions.Clone();
            options.FirstWithinTolerance = classifyOnly;
            var idealize = S.Idealize.Clone();
            var fixedOthers = S.Regions.Regions.Where(o => o.Fit?.Surface != null && !regions.Contains(o))
                                       .Select(o => (o.Name, o.Fit.Surface)).ToList();
            var results = new FitResult[jobs.Count];
            Guarded.Step($"Fitting {jobs.Count} region(s), {jobs.Sum(j => j.tris.Count):N0} triangles");
            Run(() =>
            {
                var msgs = new List<string>();
                var others = new List<(string, FittedSurface)>(fixedOthers);
                for (int i = 0; i < jobs.Count; i++)
                {
                    Token.ThrowIfCancellationRequested();
                    var (r, tris, request) = jobs[i];
                    Report($"Fitting '{r.Name}' ({i + 1} of {jobs.Count})", (double)i / jobs.Count);
                    try
                    {
                        var o = options.Clone();
                        o.Request = request;
                        var f = Session.ComputeFit(mesh, tris, o, idealize.Clone(), others);
                        results[i] = f;
                        others.Add((r.Name, f.Surface));
                        if (jobs.Count <= 20) msgs.Add($"{r.Name}: {f.Surface.Kind}, max {f.Stats.MaxAbs * 1000:0.###} mm");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { msgs.Add($"{r.Name}: {ex.Message}"); }
                }
                Guarded.Step("Fitting finished");
                return jobs.Count <= 20 ? string.Join("; ", msgs) : $"Fitted {results.Count(x => x != null)} of {jobs.Count} regions.";
            }, background: true, title: classifyOnly ? "Classifying regions" : "Fitting", then: () =>
            {
                ApplyFits(jobs.Select(j => j.region).ToList(), results);
                then?.Invoke();
            }, failed: () => ApplyFits(jobs.Select(j => j.region).ToList(), results));
        }

        /// <summary>
        /// True when every painted region already has a fit. Otherwise fits the missing ones on a worker (Esc
        /// cancels) and returns false; when that finishes, <paramref name="next"/> runs on the UI thread with the
        /// regions that now have a fit (a region whose fit failed is left out, so this never loops).
        /// </summary>
        private bool EnsureFitted(List<Region> regions, Action<List<Region>> next)
        {
            var missing = regions.Where(r => r.TriangleCount > 0 && r.Fit == null).ToList();
            if (missing.Count == 0) return true;
            Guarded.Step($"Fitting {missing.Count} region(s) before creating");
            FitRegions(missing, () =>
            {
                var ok = regions.Where(r => r.TriangleCount > 0 && r.Fit != null).ToList();
                if (ok.Count == 0) return;
                next(ok);
            });
            return false;
        }

        /// <summary>UI thread: stores the fits computed so far (also after Esc).</summary>
        private void ApplyFits(List<Region> regions, FitResult[] results)
        {
            for (int i = 0; i < regions.Count; i++) if (results[i] != null && regions[i].TriangleCount > 0) regions[i].Fit = results[i];
            ShowResult(S.ActiveRegion);
            S.RaiseChanged();
        }

        private void FitAndGrow()
        {
            if (!NeedRegion()) return;
            ApplyFitSettings();
            var r = S.ActiveRegion;
            Session.GrowSnapshot snap;
            try { snap = S.SnapshotForGrow(r); }
            catch (InvalidOperationException ex) { SetStatus(ex.Message); return; }
            Session.GrowResult result = null;
            // The worker grows a private copy of the triangle owners; the result is applied here, on the UI thread.
            Run(() =>
            {
                result = Session.ComputeFitAndGrow(snap, Token, Report);
                return $"Fit + grow '{snap.Name}': {result.Fit.Surface.Kind}, {result.Added.Count:N0} triangles to add";
            }, background: true, title: $"Fit + grow '{r.Name}'", then: () =>
            {
                Guarded.Step($"Fit + grow apply: {result.Added.Count:N0} triangles");
                SetStatus(S.ApplyFitAndGrow(r, snap, result));
                ShowResult(S.ActiveRegion);
            });
        }

        private void GrowToSurface()
        {
            var r = S.ActiveRegion;
            if (r?.Fit?.Surface == null) { SetStatus("Fit the active region first."); return; }
            ApplyFitSettings();
            SetStatus($"Added {S.GrowToSurface(r):N0} triangles within tolerance. Fit again to refine.");
        }

        // ================================================================== files / output

        private void LoadMesh() => LoadMesh(null);

        private void LoadMesh(Action after)
        {
            using (var dlg = new OpenFileDialog { Filter = "Meshes (*.stl;*.obj;*.ply)|*.stl;*.obj;*.ply|All files|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                double scale = Units[_units.SelectedIndex].scale;
                string file = dlg.FileName;
                MeshFit.Core.Mesh.TriMesh mesh = null;
                Run(() =>
                {
                    Report($"Reading {System.IO.Path.GetFileName(file)}", null);
                    mesh = MeshFit.Core.Mesh.MeshIO.Load(file, scale);
                    Token.ThrowIfCancellationRequested();
                    Report("Building the search tree", null);
                    _ = mesh.Bvh;
                    return $"Read {mesh.TriangleCount:N0} triangles.";
                }, background: true, title: "Loading mesh", then: () =>
                {
                    _addin.InstallMesh(mesh, file, scale);
                    SetTool(PaintTool.SmartFill);
                    SetStatus("Mesh loaded. Click or drag on a smooth area to paint the first region.");
                    after?.Invoke();
                });
            }
        }

        private bool CreateSurfaces(List<Region> regions, bool autoNext = true)
        {
            regions = regions.Where(r => r.TriangleCount > 0).ToList();
            if (regions.Count == 0) { SetStatus("No painted region to create a surface from."); return false; }
            ApplyFitSettings();
            if (!EnsureFitted(regions, ok => CreateSurfaces(ok, autoNext))) return false;

            var existing = regions.Where(r => _addin.FindFeature(r) != null).ToList();
            bool replace = false;
            if (existing.Count > 0)
            {
                var answer = MessageBox.Show(this,
                    $"{string.Join(", ", existing.Select(r => r.Name))} already {(existing.Count == 1 ? "has a surface" : "have surfaces")}.\n\n" +
                    "Yes = replace (delete the old surface feature)\nNo = keep the old one and add a new surface",
                    "MeshFit", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (answer == DialogResult.Cancel) return false;
                replace = answer == DialogResult.Yes;
            }
            Run(() => { using (_addin.KeepView()) return _addin.CreateSurfaces(regions, r => replace, Report); }, title: "Creating surfaces");
            bool created = regions.Any(r => r.FeatureName != null);
            if (autoNext && regions.Count == 1 && regions[0] == S.ActiveRegion && regions[0].FeatureName != null) AfterCreate();
            _result.Text = _status.Text;
            return created;
        }

        private void ExportIges()
        {
            var fitted = All().Where(r => r.Fit != null).ToList();
            if (fitted.Count == 0) { SetStatus("Fit some regions first."); return; }
            ApplyFitSettings();
            using (var dlg = new SaveFileDialog { Filter = "IGES (*.igs)|*.igs", FileName = "MeshFit surfaces.igs" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Run(() => { _addin.ExportIges(dlg.FileName, fitted); return $"Exported {fitted.Count} surfaces to {dlg.FileName}"; });
            }
        }

        private bool _lastSaveOk;

        private void SaveProject()
        {
            _lastSaveOk = false;
            if (!NeedMesh()) return;
            using (var dlg = new SaveFileDialog { Filter = "MeshFit project (*.meshfit)|*.meshfit" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Run(() => { _addin.SaveProject(dlg.FileName); _lastSaveOk = true; return "Project saved."; });
            }
        }

        private void OpenProject()
        {
            using (var dlg = new OpenFileDialog { Filter = "MeshFit project (*.meshfit)|*.meshfit" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string file = dlg.FileName;
                (MeshFit.Core.Mesh.TriMesh, MeshFit.Core.Selection.RegionSet, MeshFit.Core.Project.ProjectFile.Header) project = default;
                Run(() =>
                {
                    Report("Reading project and mesh", null);
                    project = SwAddin.ReadProject(file);
                    return "Project read.";
                }, background: true, title: "Opening project", then: () =>
                {
                    _addin.InstallProject(project);
                    SetStatus("Project loaded. Use Fit all to recompute the surfaces.");
                });
            }
        }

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
