using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// "Selection Tools" PropertyManager page: opens on the left when a selection tool (Flood Fill, Paint Brush,
    /// Rectangle …) is started outside the other MeshFit pages, and shows that tool's settings, the region
    /// commands and the display switches. ✔ / ✖ end the selection tool. Esc first clears the selection (the page
    /// comes back), a second Esc ends the tool.
    /// </summary>
    [ComVisible(true)]
    public sealed class SelectionPage : PageBase
    {
        private enum Id
        {
            GTool = 1, OptFlood, OptBrush, OptRect, OptFree, OptFillet, OptShell, OptPick, Remove,
            GSet = 20, DiaLbl, Diameter, FloodLbl, FloodAngle, StopFillets, BlendLbl, Blend, TolLbl, Tol, ActiveOnly,
            GReg = 40, Active, Clear, New, Extend, Enlarge, Shrink, FillIslands, CleanUp,
            GDisp = 60, RegionColors, Curvature,
        }

        private static readonly (Id id, PaintTool tool, string text, string tip)[] Tools =
        {
            (Id.OptFlood, PaintTool.SmartFill, "Flood Fill", "Click or drag: fills the smooth area up to creases and (with Stop at fillets) blends"),
            (Id.OptBrush, PaintTool.Brush, "Paint Brush", "Drag to paint inside the circle. Ctrl+click = straight stroke, Ctrl/Shift+wheel = size"),
            (Id.OptRect, PaintTool.Rectangle, "Rectangle", "Drag a box: selects the visible triangles inside it"),
            (Id.OptFree, PaintTool.Freehand, "Freehand", "Drag an outline: selects the visible triangles inside it"),
            (Id.OptFillet, PaintTool.Fillet, "Fillet Band", "Click a fillet or blend to select the whole band"),
            (Id.OptShell, PaintTool.FillConnected, "Whole Shell", "Click to select a whole connected piece"),
            (Id.OptPick, PaintTool.PickRegion, "Pick Region", "Click a region to make it the active one"),
        };

        private readonly Dictionary<Id, PropertyManagerPageOption> _tools = new Dictionary<Id, PropertyManagerPageOption>();
        private PropertyManagerPageCheckbox _remove, _stopFillets, _activeOnly, _regionColors, _curvature;
        private PropertyManagerPageNumberbox _diameter, _floodAngle, _blend, _tol;
        private PropertyManagerPageLabel _active;

        internal SelectionPage(SwAddin addin) : base(addin, "Selection Tools") { }

        protected override bool CanReopen => true;

        protected override void Build()
        {
            var gt = Group((int)Id.GTool, "Selection Mode");
            foreach (var (id, _, text, tip) in Tools) _tools[id] = Option(gt, (int)id, text, tip);
            _remove = Check(gt, (int)Id.Remove, "Remove (unselect)", "The selection modes remove triangles instead of adding them (Shift = temporary)");

            var gs = Group((int)Id.GSet, "Settings");
            _diameter = Number(gs, (int)Id.DiaLbl, (int)Id.Diameter, "Brush diameter", "Paint Brush size (Ctrl/Shift + wheel in the view)",
                swNumberboxUnitType_e.swNumberBox_Length, 1e-5, 10, 0.001);
            _floodAngle = Number(gs, (int)Id.FloodLbl, (int)Id.FloodAngle, "Flood Fill edge angle", "Flood Fill stops at edges sharper than this",
                swNumberboxUnitType_e.swNumberBox_Angle, 0.001, Math.PI / 2, Math.PI / 180);
            _stopFillets = Check(gs, (int)Id.StopFillets, "Stop at fillets", "Flood Fill and Extend to similar stop where a tangent fillet or blend starts");
            _blend = Number(gs, (int)Id.BlendLbl, (int)Id.Blend, "Fillets up to radius", "Blends tighter than this count as fillets",
                swNumberboxUnitType_e.swNumberBox_Length, 1e-4, 10, 0.001);
            _tol = Number(gs, (int)Id.TolLbl, (int)Id.Tol, "Tolerance", "Allowed deviation from the scan: Extend to similar grows over triangles within it",
                swNumberboxUnitType_e.swNumberBox_Length, 1e-6, 0.1, 0.00005);
            _activeOnly = Check(gs, (int)Id.ActiveOnly, "Only affect the active region", "Adding never takes triangles from other regions");

            var gr = Group((int)Id.GReg, "Region");
            _active = Label(gr, (int)Id.Active, "", "The region the tools paint into");
            Button(gr, (int)Id.Clear, "Clear selection (Esc)", "Unselect every triangle of the active region (Undo restores it)");
            Button(gr, (int)Id.New, "New region", "Start the next region");
            Button(gr, (int)Id.Extend, "Extend to similar", "Fit the active region and grow it over every connected triangle on the same surface (Esc cancels)");
            Button(gr, (int)Id.Enlarge, "Enlarge", "Add one ring of triangles around the active region");
            Button(gr, (int)Id.Shrink, "Shrink", "Remove the outer ring of triangles");
            Button(gr, (int)Id.FillIslands, "Fill islands", "Fill unpainted holes enclosed by the active region");
            Button(gr, (int)Id.CleanUp, "Clean up", "Remove specks, fill holes, smooth the jagged edge");

            var gd = Group((int)Id.GDisp, "Display");
            _regionColors = Check(gd, (int)Id.RegionColors, "Region colours", "Colour the scan by region (always on while Flood Fill or Paint Brush is active)");
            _curvature = Check(gd, (int)Id.Curvature, "Curvature map", "Show fillets and feature lines");
        }

        protected override void RefreshControls()
        {
            Message("Select on the scan with the chosen mode. Esc clears the selection; Esc again (or ✔) ends the selection tool.");
            foreach (var (id, tool, _, _) in Tools) if (_tools.TryGetValue(id, out var o)) SetChecked(o, S.Tool == tool);
            SetChecked(_remove, S.RemoveMode);
            SetValue(_diameter, S.BrushRadius * 2);
            SetValue(_floodAngle, S.SmartAngleDeg * Math.PI / 180);
            SetChecked(_stopFillets, S.StopAtFillets);
            SetValue(_blend, S.BlendRadius);
            SetValue(_tol, S.FitOptions.Tolerance);
            SetChecked(_activeOnly, S.ActiveRegionOnly);
            var a = S.ActiveRegion;
            SetCaption(_active, a == null ? "No active region" : "Active: " + a.Name);   // no triangle count: one write per region, not per brush dab
            SetChecked(_regionColors, S.ShowRegions);
            SetChecked(_curvature, S.ShowCurvature);
        }

        protected override void Closed(bool ok)
        {
            var c = Addin.Control;
            if (ClosedByEscape) c?.SelectionPanelEscaped();
            else if (ClosedByUser) Addin.SetToolFromPage(PaintTool.None);
            // Closed because another command took over: end the tool unless another MeshFit page is now open.
            else Addin.Post(() => { if (!Addin.AnyPageOpen) Addin.SetToolFromPage(PaintTool.None); });
        }

        protected override void OptionChecked(int id)
        {
            foreach (var (tid, tool, _, _) in Tools) if ((int)tid == id) Addin.SetToolFromPage(tool);
        }

        protected override void ButtonPressed(int id)
        {
            switch ((Id)id)
            {
                case Id.Clear: Addin.Do(Cmd.ClearRegion); break;
                case Id.New: Addin.Do(Cmd.NewRegion); break;
                case Id.Extend: Addin.Do(Cmd.FitAndGrow); break;
                case Id.Enlarge: Addin.Do(Cmd.GrowRing); break;
                case Id.Shrink: Addin.Do(Cmd.ShrinkRing); break;
                case Id.FillIslands: Addin.Do(Cmd.FillIslands); break;
                case Id.CleanUp: Addin.Do(Cmd.CleanUp); break;
            }
        }

        protected override void CheckChanged(int id, bool check)
        {
            var c = Addin.Control;
            switch ((Id)id)
            {
                case Id.Remove: if (S.RemoveMode == check) return; S.RemoveMode = check; break;
                case Id.StopFillets: if (c != null) c.StopAtFillets = check; break;
                case Id.ActiveOnly: if (c != null) c.ActiveOnly = check; break;
                case Id.RegionColors: if (c != null) c.RegionColors = check; break;
                case Id.Curvature: if (c != null) c.CurvatureMap = check; break;
                default: return;
            }
            S.RaiseChanged(); // queued page refresh, not inside SOLIDWORKS's notification
        }

        protected override void NumberChanged(int id, double value)
        {
            if (value <= 0) return;
            switch ((Id)id)
            {
                case Id.Diameter: Addin.Control?.SetBrushDiameter(value); break;
                case Id.FloodAngle: Addin.Control?.SetFloodAngle(value * 180 / Math.PI); break;
                case Id.Blend: Addin.Control?.SetBlendRadius(value); break;
                case Id.Tol: Addin.SetTolerance(value); break;
            }
        }
    }
}
