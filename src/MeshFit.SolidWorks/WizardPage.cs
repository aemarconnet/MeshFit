using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using MeshFit.Core.Analysis;
using MeshFit.Core.Fitting;
using MeshFit.Core.Geometry;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Region = MeshFit.Core.Selection.Region;

namespace MeshFit.SolidWorks
{
    internal enum WizardKind { Primitives, Extrusion, Revolution, MeshFit, Reference }

    /// <summary>What Surface Primitives / Reference Geometry create from a fitted region.</summary>
    internal enum PrimitiveOutput { Surface, Reference, Both }

    /// <summary>
    /// Modeling wizards named after Geomagic Design X's: Surface Primitives, Extrusion Wizard, Revolution Wizard
    /// and Mesh Fit. Each takes regions as input (click them on the scan), previews the result with the deviation
    /// map, and creates SOLIDWORKS features on ✔. The pushpin works as Design X's Lock: the wizard stays open.
    /// </summary>
    [ComVisible(true)]
    public sealed class WizardPage : PageBase
    {
        private enum Id
        {
            GSel = 1, List, Summary, AddActive, RemovePicked, ClearAll,
            GShape = 20, Auto, Plane, Cylinder, Cone, Sphere, Torus,
            GOpt = 40, TolLbl, Tol, Clean, ExtLbl, Extend, SnapLbl, Snap, CpuLbl, Cpu, CpvLbl, Cpv, SmoothLbl, Smooth,
            GPlane = 60, PlaneInfo, PlaneAuto, PlaneAutoCheck,
            GRes = 70, Preview, Result, Live,
            GOut = 80, OutSurface, OutReference, OutBoth,
            GDir = 90, DirAuto, DirNext, DirX, DirY, DirZ, DirPlane, DirXLbl, DirXv, DirYLbl, DirYv, DirZLbl, DirZv, DirCustom,
        }

        private static readonly (Id id, FitRequest req, string text)[] Shapes =
        {
            (Id.Auto, FitRequest.Auto, "Automatic (simplest within tolerance)"), (Id.Plane, FitRequest.Plane, "Plane"),
            (Id.Cylinder, FitRequest.Cylinder, "Cylinder"), (Id.Cone, FitRequest.Cone, "Cone"),
            (Id.Sphere, FitRequest.Sphere, "Sphere"), (Id.Torus, FitRequest.Torus, "Torus"),
        };

        private readonly WizardKind _kind;
        // Extrusion direction: null = automatic (best guess from the normals), otherwise used exactly as given.
        private Vec3? _direction;
        private string _directionText = "automatic (best guess)";
        private List<(Vec3 Direction, double Residual)> _candidates;
        private string _candidatesFor;
        private int _candidate = -1;
        private double _cx, _cy, _cz = 1;
        private PropertyManagerPageNumberbox _dirX, _dirY, _dirZ;
        private PropertyManagerPageNumberbox _tol, _extend, _snap, _cpu, _cpv, _smooth;
        private PropertyManagerPageCheckbox _clean;
        private readonly Dictionary<Id, PropertyManagerPageOption> _shapes = new Dictionary<Id, PropertyManagerPageOption>();
        private FitRequest _shape = FitRequest.Auto;
        private PrimitiveOutput _output;
        private readonly Dictionary<Id, PropertyManagerPageOption> _outputs = new Dictionary<Id, PropertyManagerPageOption>();
        private bool IsPrimitives => _kind == WizardKind.Primitives || _kind == WizardKind.Reference;
        private const string StartText = "Tick 'Live preview' to see the fit; it updates when you change regions or options.";
        private string _resultText = StartText;
        private PropertyManagerPageCheckbox _planeAuto, _liveBox;
        private SwAddin.SketchPlaneChoice _sketchOn, _selectedPlane;

        // Live preview: checkboxes render in the SOLIDWORKS 2026 PropertyManager where buttons often don't.
        // Changes mark the preview stale; a timer on the UI thread re-fits once SOLIDWORKS and MeshFit are idle.
        // _once: one preview although Live preview is off (a direction was chosen). The Live preview box itself is
        // only ever changed by the user: the page cannot re-tick it once it is up.
        private bool _live, _stale, _once;
        private System.Windows.Forms.Timer _timer;

        internal WizardPage(SwAddin addin, WizardKind kind) : base(addin, TitleOf(kind))
        {
            _kind = kind;
            _output = kind == WizardKind.Reference ? PrimitiveOutput.Reference : PrimitiveOutput.Surface;
        }

        internal static string TitleOf(WizardKind k) =>
            k == WizardKind.Primitives ? "Surface Primitives" : k == WizardKind.Extrusion ? "Extrusion Wizard" :
            k == WizardKind.Revolution ? "Revolution Wizard" : k == WizardKind.Reference ? "Reference Geometry" : "Mesh Fit";

        private string Guide =>
            _kind == WizardKind.Reference ? "Click regions on the scan: a flat region gives a reference plane, a cylinder, cone or torus gives its central axis, a sphere its centre point. Preview fits them; ✔ creates them." :
            _kind == WizardKind.Primitives ? "Click the regions to turn into planes, cylinders, cones, spheres or tori. Preview fits them; ✔ creates them (as surfaces or as reference planes / axes, see Create as)." :
            _kind == WizardKind.Extrusion ? "Click the side regions of the extruded feature. MeshFit finds the direction and sketches the profile with lines and arcs, shown on the scan (lines yellow, arcs blue, joints green = tangent, orange = corner). ✔ creates exactly that sketch and the extruded surface." :
            _kind == WizardKind.Revolution ? "Click the regions of the revolved feature. MeshFit finds the axis and sketches the profile with lines and arcs, shown on the scan (lines yellow, arcs blue, joints green = tangent, orange = corner). ✔ creates exactly that sketch and the revolved surface." :
            "Click the freeform region(s). Preview fits a B-spline surface; ✔ creates it.";

        protected override void Build()
        {
            var gs = Group((int)Id.GSel, "Regions");
            Button(gs, (int)Id.AddActive, "Add active region", "Add the active region (the one being painted) to the selection");
            Button(gs, (int)Id.ClearAll, "Clear", "Unpick every region of this feature (the regions themselves stay). Click regions on the scan to pick or unpick them; the message above counts them");

            if (IsPrimitives)
            {
                var gm = Group((int)Id.GShape, "Shape");
                foreach (var (id, _, text) in Shapes) _shapes[id] = Option(gm, (int)id, text, text == "Plane" ? "Flat face" : text);

                // Like Mesh2Surface's output choice: native surfaces, or the reference geometry behind them.
                var gc = Group((int)Id.GOut, "Create as");
                _outputs[Id.OutSurface] = Option(gc, (int)Id.OutSurface, "Surfaces", "Trimmed surface patches (planar, cylindrical, conical …)");
                _outputs[Id.OutReference] = Option(gc, (int)Id.OutReference, "Reference geometry (plane / axis)",
                    "Plane → reference plane; cylinder, cone, torus → central axis; sphere → centre point. Model from the true core geometry.");
                _outputs[Id.OutBoth] = Option(gc, (int)Id.OutBoth, "Both", "Surfaces and their reference planes / axes");
            }

            var go = Group((int)Id.GOpt, "Options");
            _tol = Number(go, (int)Id.TolLbl, (int)Id.Tol, "Tolerance", "Allowed deviation from the scan", swNumberboxUnitType_e.swNumberBox_Length, 1e-6, 0.1, 0.00005);
            if (_kind != WizardKind.MeshFit)
                _clean = Check(go, (int)Id.Clean, "Clean geometry", "Snap directions to X/Y/Z and other features, coaxial, tangent fillets, round dimensions — within tolerance");
            if (IsPrimitives || _kind == WizardKind.MeshFit)
                _extend = Number(go, (int)Id.ExtLbl, (int)Id.Extend, "Extend past the region (%)", "How far the surface (or the axis) runs past the region's edge",
                    swNumberboxUnitType_e.swNumberBox_UnitlessDouble, 0, 200, 5);
            if (_kind == WizardKind.Extrusion || _kind == WizardKind.Revolution)
                _snap = Number(go, (int)Id.SnapLbl, (int)Id.Snap, "Snap direction to X/Y/Z within", "Directions and axes this close to a model axis become exactly parallel to it",
                    swNumberboxUnitType_e.swNumberBox_Angle, 0, 10 * Math.PI / 180, Math.PI / 180);
            if (_kind == WizardKind.MeshFit)
            {
                _cpu = Number(go, (int)Id.CpuLbl, (int)Id.Cpu, "Control points U (0 = auto)", "B-spline control points along U", swNumberboxUnitType_e.swNumberBox_UnitlessInteger, 0, 200, 1);
                _cpv = Number(go, (int)Id.CpvLbl, (int)Id.Cpv, "Control points V (0 = auto)", "B-spline control points along V", swNumberboxUnitType_e.swNumberBox_UnitlessInteger, 0, 200, 1);
                _smooth = Number(go, (int)Id.SmoothLbl, (int)Id.Smooth, "Smoothing (10^x)", "Higher (e.g. -8) = fairer, lower = closer to the scan", swNumberboxUnitType_e.swNumberBox_UnitlessInteger, -14, -2, 1);
            }

            if (_kind == WizardKind.Extrusion)
            {
                // No selection box: in SOLIDWORKS 2026 (WPF PropertyManager) a selection box on this page left its
                // buttons undrawn, and every crash so far came from a SOLIDWORKS selection while a wizard page was
                // open. The plane is taken from the selection made before the wizard opens instead.
                // The message at the top of the page names the sketch plane in use (a label here could not be updated).
                var gp = Group((int)Id.GPlane, "Sketch Plane");
                _planeAuto = Check(gp, (int)Id.PlaneAutoCheck, "Automatic plane", "Ignore the plane selected before opening and let MeshFit place the sketch plane");

                // Buttons, not option buttons: the page cannot re-tick options once it is up (SOLIDWORKS 2026), and
                // clicking an option that already shows ticked sends nothing. The message above names the direction.
                var gd = Group((int)Id.GDir, "Extrusion Direction");
                Button(gd, (int)Id.DirNext, "Try another direction", "Step to the next likely direction (principal axes of the surface normals, then X, Y, Z), best fit first");
                Button(gd, (int)Id.DirAuto, "Automatic", "Let MeshFit find the direction from the surface normals (the default)");
                Button(gd, (int)Id.DirX, "Along X", "Extrude exactly along the model X axis");
                Button(gd, (int)Id.DirY, "Along Y", "Extrude exactly along the model Y axis");
                Button(gd, (int)Id.DirZ, "Along Z", "Extrude exactly along the model Z axis");
                Button(gd, (int)Id.DirPlane, "Normal to the selected plane", "Extrude square to the plane or planar face selected before the wizard opened");
                _dirX = Number(gd, (int)Id.DirXLbl, (int)Id.DirXv, "Custom direction X", "X component of your own direction (any length)", swNumberboxUnitType_e.swNumberBox_UnitlessDouble, -1000, 1000, 0.1);
                _dirY = Number(gd, (int)Id.DirYLbl, (int)Id.DirYv, "Custom direction Y", "Y component of your own direction", swNumberboxUnitType_e.swNumberBox_UnitlessDouble, -1000, 1000, 0.1);
                _dirZ = Number(gd, (int)Id.DirZLbl, (int)Id.DirZv, "Custom direction Z", "Z component of your own direction", swNumberboxUnitType_e.swNumberBox_UnitlessDouble, -1000, 1000, 0.1);
                // Still building, the one time writes are allowed: the page object is reused, so the boxes must show
                // the X, Y, Z remembered from last time, which is what "Use custom direction" takes.
                SetValue(_dirX, _cx);
                SetValue(_dirY, _cy);
                SetValue(_dirZ, _cz);
                Button(gd, (int)Id.DirCustom, "Use custom direction", "Extrude along the X, Y, Z entered above");
            }

            var gr = Group((int)Id.GRes, "Result");
            _liveBox = Check(gr, (int)Id.Live, "Live preview", "Fit now and again whenever the regions or options change (Esc cancels a running fit)");
            Button(gr, (int)Id.Preview, "Preview", "Fit now and show the deviation map (Esc cancels)");
        }

        protected override void Opened()
        {
            S.WizardRegions.Clear();
            if (S.ActiveRegion != null && S.ActiveRegion.TriangleCount > 0) S.WizardRegions.Add(S.ActiveRegion.Id);
            _sketchOn = _selectedPlane = _kind == WizardKind.Extrusion ? Addin.TakeSelectedPlane() : null;
            _direction = null; _directionText = "automatic (best guess)"; _candidates = null; _candidate = -1;
            S.WizardActive = true;
            S.PickHandler = Toggle;
            // The sketch wizards always show what ✔ will create: the profile is previewed from the start.
            bool sketched = _kind == WizardKind.Extrusion || _kind == WizardKind.Revolution;
            _resultText = sketched ? "Click the regions of the feature: the profile sketch appears on the scan." : StartText;
            _live = _stale = sketched;
            _once = false;
            StartTimer();
            Addin.SetToolFromPage(PaintTool.PickRegion);
            S.RaiseChanged();
        }

        private bool Toggle(Region r)
        {
            if (!S.WizardRegions.Remove(r.Id)) S.WizardRegions.Add(r.Id);
            S.ActiveRegion = r;
            S.ClearSketchPreview();
            Stale();
            S.RaiseChanged();
            return true;
        }

        private void Stale()
        {
            _stale = true;
            if (_live || _once) _resultText = "Updating…";
        }

        private void StartTimer()
        {
            StopTimer();
            _timer = new System.Windows.Forms.Timer { Interval = 400 };
            _timer.Tick += (s, e) => Guarded.Run($"{Title} live preview", Tick);
            _timer.Start();
        }

        private void StopTimer()
        {
            if (_timer == null) return;
            try { _timer.Stop(); _timer.Dispose(); } catch { /* best effort */ }
            _timer = null;
        }

        private void Tick()
        {
            if (!(_live || _once) || !_stale || S.Busy || S.IsStroking || !S.WizardActive) return;
            _stale = _once = false;
            RunPreview();
        }

        private void RunPreview()
        {
            var regions = Selected();
            if (regions.Count == 0) { _resultText = "Click one or more regions on the scan."; Refresh(); return; }
            _resultText = "Fitting…";
            Refresh();
            Addin.Control?.WizardPreview(_kind, regions, Request, text => { _resultText = text; Refresh(); }, _kind == WizardKind.Extrusion ? _sketchOn : null,
                _kind == WizardKind.Extrusion ? _direction : null);
        }

        // ------------------------------------------------------------------ extrusion direction

        private void SetDirection(Vec3? d, string text)
        {
            if (d.HasValue && !(d.Value.Length > 1e-9)) { S.Say("That direction has no length: enter a custom X, Y, Z that is not all zero."); return; }
            _direction = d?.Normalized();
            _directionText = text;
            Guarded.Write($"{Title}: direction {text}");
            S.Say("Extrusion direction: " + text + ". The preview updates.");
            _once = true;   // a direction change is only useful when you see its result, also with Live preview off
            Stale();
            S.RaiseChanged();
        }

        /// <summary>The next candidate direction that differs from the one in use (cycles; best fit first).</summary>
        private void NextDirection()
        {
            var regions = Selected();
            if (regions.Count == 0 || S.Mesh == null) { S.Say("Click the regions of the feature first."); return; }
            var tris = regions.SelectMany(r => S.Regions.TriangleListOf(r.Id)).ToList();
            // The candidates depend on the regions and on the snap angle (they are snapped like the automatic direction).
            double snap = Addin.Control?.SnapDegrees ?? 1;
            string key = tris.Count + ":" + snap.ToString("R", CultureInfo.InvariantCulture) + ":" + string.Join(",", regions.Select(r => r.Id).OrderBy(i => i));
            if (_candidates == null || _candidatesFor != key)
            {
                Guarded.Step($"{Title}: finding extrusion directions for {regions.Count} region(s), {tris.Count:N0} triangles");
                _candidates = SketchProfiles.ExtrusionDirections(S.Mesh, tris, snap);
                Guarded.Step($"{Title}: {_candidates.Count} candidate direction(s)");
                _candidatesFor = key;
                _candidate = -1;
            }
            // The direction now in use: the chosen one, or the automatic choice for these regions, which is the best
            // candidate (not the last preview: that may be of other regions, or not there yet).
            Vec3 current = _direction ?? _candidates[0].Direction;
            for (int k = 1; k <= _candidates.Count; k++)
            {
                int i = (_candidate + k + _candidates.Count) % _candidates.Count;
                var (d, res) = _candidates[i];
                if (Math.Abs(current.Normalized().Dot(d)) > Math.Cos(2 * Math.PI / 180)) continue;
                _candidate = i;
                SetDirection(d, $"guess {i + 1} of {_candidates.Count} {TaskPaneControl.DirText(d)}, normals off by {Math.Asin(Math.Min(1, res)) * 180 / Math.PI:0.#}°");
                return;
            }
            S.Say("No other direction to try for these regions.");
        }

        protected override void Closed(bool ok)
        {
            StopTimer();
            _live = _stale = _once = false;
            S.WizardActive = false;
            S.PickHandler = null;
            S.WizardRegions.Clear();
            S.ClearSketchPreview();
            Addin.SetToolFromPage(PaintTool.None);
            S.RaiseChanged();
        }

        private List<Region> Selected() =>
            S.Regions == null ? new List<Region>() :
            S.WizardRegions.Select(id => S.Regions.Find(id)).Where(r => r != null && r.TriangleCount > 0).ToList();

        protected override void RefreshControls()
        {
            var sel = Selected();
            // Controls are not rewritten once the page is up (PageBase): the selection and the result show here.
            Message(Guide + "\n\n" + (sel.Count == 0 ? "No region selected." : $"{sel.Count} region(s), {sel.Sum(r => r.TriangleCount):N0} triangles") +
                    (_kind == WizardKind.Extrusion ? "\nDirection: " + _directionText +
                        (_sketchOn != null ? $"\nSketch plane: '{_sketchOn.Name}' (selected before opening)." :
                         _selectedPlane != null ? $"\nSketch plane: automatic. Untick 'Automatic plane' to sketch on '{_selectedPlane.Name}'." :
                         "\nSketch plane: automatic. To sketch on your own plane, close the wizard, select a plane or planar face, and open it again.") : "") +
                    (string.IsNullOrEmpty(_resultText) ? "" : "\n" + _resultText));
            double tol = S.FitOptions.Tolerance;
            SetValue(_tol, tol);
            SetChecked(_clean, S.Idealize.RoundDimensions || S.Idealize.SnapToAxes);
            SetValue(_extend, S.ExtentMargin * 100);
            var c = Addin.Control;
            if (c != null)
            {
                SetValue(_snap, c.SnapDegrees * Math.PI / 180);
                SetValue(_cpu, S.FitOptions.Freeform.ControlPointsU);
                SetValue(_cpv, S.FitOptions.Freeform.ControlPointsV);
                SetValue(_smooth, Math.Round(Math.Log10(Math.Max(1e-14, S.FitOptions.Freeform.Smoothing))));
            }
            foreach (var (id, req, _) in Shapes) if (_shapes.TryGetValue(id, out var o)) SetChecked(o, _shape == req);
            foreach (var kv in _outputs) SetChecked(kv.Value, OutputOf(kv.Key) == _output);
            SetChecked(_planeAuto, _sketchOn == null);
            SetChecked(_liveBox, _live);
        }

        private FitRequest Request => _kind == WizardKind.MeshFit ? FitRequest.Freeform : _shape;

        protected override void ButtonPressed(int id)
        {
            switch ((Id)id)
            {
                case Id.AddActive:
                    if (S.ActiveRegion != null && S.ActiveRegion.TriangleCount > 0) { S.WizardRegions.Add(S.ActiveRegion.Id); Stale(); S.RaiseChanged(); }
                    break;
                case Id.ClearAll: S.WizardRegions.Clear(); S.ClearSketchPreview(); Stale(); S.RaiseChanged(); break;
                case Id.DirNext: NextDirection(); break;
                case Id.DirAuto: _candidate = -1; SetDirection(null, "automatic (best guess)"); break;
                case Id.DirX: SetDirection(Vec3.UnitX, "along X"); break;
                case Id.DirY: SetDirection(Vec3.UnitY, "along Y"); break;
                case Id.DirZ: SetDirection(Vec3.UnitZ, "along Z"); break;
                case Id.DirPlane:
                    if (_selectedPlane == null) S.Say("No plane was selected before the wizard opened. Close it, select a plane or planar face, and open it again.");
                    else SetDirection(_selectedPlane.Frame.ZAxis, $"normal to '{_selectedPlane.Name}' {TaskPaneControl.DirText(_selectedPlane.Frame.ZAxis)}");
                    break;
                case Id.DirCustom:
                    var v = new Vec3(_cx, _cy, _cz);
                    SetDirection(v, "custom " + TaskPaneControl.DirText(v.Length > 1e-9 ? v.Normalized() : v));
                    break;
                case Id.PlaneAuto: _sketchOn = null; Stale(); Refresh(); break;
                case Id.Preview:
                    if (Selected().Count == 0) { S.Say("Click one or more regions on the scan first."); return; }
                    _stale = _once = false;
                    RunPreview();
                    break;
            }
        }

        protected override Action Accept()
        {
            var regions = Selected();
            if (regions.Count == 0) { S.Say($"{Title}: no region selected, nothing created."); return null; }
            var kind = _kind == WizardKind.Reference ? WizardKind.Primitives : _kind;
            var req = Request; var on = _kind == WizardKind.Extrusion ? _sketchOn : null;
            var output = IsPrimitives ? _output : PrimitiveOutput.Surface;
            var dir = _kind == WizardKind.Extrusion ? _direction : null;
            return () => Addin.Control?.WizardCreate(kind, regions, req, text => { _resultText = text; }, on, output, dir);
        }

        protected override void AcceptedWhilePinned()
        {
            // Locked: start the next feature with an empty selection.
            S.WizardRegions.Clear();
            S.ClearSketchPreview();
            _stale = false;
            _resultText = "Created. Click the regions of the next feature.";
            S.RaiseChanged();
            Refresh();
        }

        protected override void OptionChecked(int id)
        {
            foreach (var (sid, req, _) in Shapes) if ((int)sid == id) { _shape = req; Stale(); }
            if (_outputs.ContainsKey((Id)id)) _output = OutputOf((Id)id);
        }

        private static PrimitiveOutput OutputOf(Id id) =>
            id == Id.OutReference ? PrimitiveOutput.Reference : id == Id.OutBoth ? PrimitiveOutput.Both : PrimitiveOutput.Surface;

        protected override void CheckChanged(int id, bool check)
        {
            switch ((Id)id)
            {
                case Id.Clean:
                    S.Idealize.RoundDimensions = S.Idealize.SnapToAxes = S.Idealize.SnapToFeatures = S.Idealize.Tangency = check;
                    Stale();
                    break;
                case Id.Live:
                    _live = check;
                    if (check) Stale(); // fits on the next tick
                    else if (_resultText == "Updating…") _resultText = StartText;
                    break;
                case Id.PlaneAutoCheck:
                    if (!check && _selectedPlane == null)
                        S.Say("No plane was selected before the wizard opened. Close it, select a plane or planar face, and open it again.");
                    _sketchOn = check ? null : _selectedPlane;
                    Stale();   // the preview moves onto the chosen plane
                    break;
            }
            S.RaiseChanged(); // queued page refresh, not inside SOLIDWORKS's notification
        }

        protected override void NumberChanged(int id, double value)
        {
            var c = Addin.Control;
            switch ((Id)id)
            {
                case Id.Tol: if (value > 0) Addin.SetTolerance(value); break;
                case Id.Extend: if (value >= 0) c?.SetExtendPercent(value); break;
                case Id.Snap: if (value >= 0 && c != null) c.SnapDegrees = value * 180 / Math.PI; break;
                case Id.Cpu: c?.SetFreeform((int)Math.Round(value), null, null); break;
                case Id.Cpv: c?.SetFreeform(null, (int)Math.Round(value), null); break;
                case Id.Smooth: c?.SetFreeform(null, null, (int)Math.Round(value)); break;
                // Custom direction components take effect with "Use custom direction".
                case Id.DirXv: _cx = value; S.Say("Custom direction X set. Press 'Use custom direction'."); return;
                case Id.DirYv: _cy = value; S.Say("Custom direction Y set. Press 'Use custom direction'."); return;
                case Id.DirZv: _cz = value; S.Say("Custom direction Z set. Press 'Use custom direction'."); return;
                default: return;
            }
            Stale();
            S.RaiseChanged();
        }

    }
}
