using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using MeshFit.Core.Fitting;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Region = MeshFit.Core.Selection.Region;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// "Region Groups" mode (as in Geomagic Design X): Auto Segment splits the scan into regions on entry,
    /// the list shows each region's surface type and fit, and the selection modes fix regions by hand.
    /// ✔ keeps the changes; ✖ undoes everything done in the mode (Redo brings it back).
    /// </summary>
    [ComVisible(true)]
    public sealed class RegionGroupsPage : PageBase
    {
        private enum Id
        {
            GSegment = 1, AngleLbl, Angle, BlendLbl, Blend, MinLbl, MinSize, Classify, AutoSegment, Resegment, AutoRecalc,
            GRegions = 20, List, Summary, NameLbl, Name, MergeLbl, MergeWith, Merge, Clear, New, Delete, Enlarge, Shrink, FillIslands, CleanUp, Extend,
            GSelect = 50, OptFlood, OptBrush, OptRect, OptFree, OptFillet, OptShell, OptPick, Remove, DiaLbl, Diameter, FloodLbl, FloodAngle,
            GDisplay = 80, ShowDeviation, ShowCurvature, ShowPreview, ShowMesh,
            GMerge = 100, MergePick, MergeDo, MergeClear,
        }

        private PropertyManagerPageNumberbox _angle, _blend, _minSize, _diameter, _floodAngle;
        private PropertyManagerPageCheckbox _classify, _remove, _showDev, _showCurv, _showPrev, _showMesh;
        private readonly Dictionary<Id, PropertyManagerPageOption> _tools = new Dictionary<Id, PropertyManagerPageOption>();

        private double _angleDeg = 20;
        private int _minTriangles = 200;
        // Auto Segment only splits the scan into groups; fitting (classifying) every group is optional.
        private bool _classifyOn = false;
        private int _startUndo;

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

        internal RegionGroupsPage(SwAddin addin) : base(addin, "Region Groups") { }

        protected override bool CanReopen => true;

        protected override void Build()
        {
            var gs = Group((int)Id.GSegment, "Auto Segment");
            _angle = Number(gs, (int)Id.AngleLbl, (int)Id.Angle, "Crease angle", "Regions split where neighbouring triangles turn sharper than this",
                swNumberboxUnitType_e.swNumberBox_Angle, Math.PI / 180, Math.PI / 2, Math.PI / 180);
            _blend = Number(gs, (int)Id.BlendLbl, (int)Id.Blend, "Fillets up to radius", "Blends tighter than this become their own regions (needs the curvature analysis)",
                swNumberboxUnitType_e.swNumberBox_Length, 1e-4, 1, 0.001);
            _minSize = Number(gs, (int)Id.MinLbl, (int)Id.MinSize, "Smallest region (triangles)", "Smaller pieces join the neighbouring region",
                swNumberboxUnitType_e.swNumberBox_UnitlessInteger, 1, 1e6, 10);
            Button(gs, (int)Id.Resegment, "Recalculate with these settings", "Segment the scan again with the crease angle, fillet radius and smallest region above. Groups that already have a SOLIDWORKS feature are kept; Undo brings the old groups back");
            _classify = Check(gs, (int)Id.Classify, "Also fit every group (slower)", "Off: Auto Segment only splits the scan into groups. On: each group is also fitted so the list shows plane, cylinder, cone …");
            Button(gs, (int)Id.AutoSegment, "Auto Segment the rest", "Split only the unassigned part of the scan into regions (existing groups stay)");

            // The page shows no region list: SOLIDWORKS 2026 faulted refilling it. The task pane lists the regions,
            // and the message at the top of this page names the active region and the totals.
            var gm = Group((int)Id.GMerge, "Merge Regions");
            Button(gm, (int)Id.MergePick, "Pick regions to merge", "Then click regions in the view: each click adds or removes one (cyan). The active region is picked first");
            Button(gm, (int)Id.MergeDo, "Merge picked regions", "Join every picked region into one (the biggest keeps its name). Undo splits them again");
            Button(gm, (int)Id.MergeClear, "Clear picked regions", "Unpick every region and stop picking; nothing is deleted or changed");

            var gr = Group((int)Id.GRegions, "Regions");
            Button(gr, (int)Id.New, "Insert region", "Start a new empty region; paint it with a selection mode");
            Button(gr, (int)Id.Delete, "Delete region", "Delete the active region; its triangles become unassigned (Undo restores it)");
            Button(gr, (int)Id.Extend, "Extend to similar", "Fit the active region and grow it over every connected triangle on the same surface (Esc cancels)");
            Button(gr, (int)Id.Enlarge, "Enlarge", "Add one ring of triangles around the active region");
            Button(gr, (int)Id.Shrink, "Shrink", "Remove the outer ring of triangles");
            Button(gr, (int)Id.FillIslands, "Fill islands", "Fill unpainted holes enclosed by the active region");
            Button(gr, (int)Id.CleanUp, "Clean up", "Remove specks, fill holes, smooth the jagged edge");

            var gsel = Group((int)Id.GSelect, "Selection Mode");
            foreach (var (id, _, text, tip) in Tools) _tools[id] = Option(gsel, (int)id, text, tip);
            _remove = Check(gsel, (int)Id.Remove, "Remove (unselect)", "The selection modes remove triangles instead of adding them (Shift = temporary)");
            _diameter = Number(gsel, (int)Id.DiaLbl, (int)Id.Diameter, "Brush diameter", "Paint Brush size (Ctrl/Shift + wheel in the view)",
                swNumberboxUnitType_e.swNumberBox_Length, 1e-5, 10, 0.001);
            _floodAngle = Number(gsel, (int)Id.FloodLbl, (int)Id.FloodAngle, "Flood Fill edge angle", "Flood Fill stops at edges sharper than this",
                swNumberboxUnitType_e.swNumberBox_Angle, 0.001, Math.PI / 2, Math.PI / 180);

            var gd = Group((int)Id.GDisplay, "Display", expanded: false);
            _showDev = Check(gd, (int)Id.ShowDeviation, "Deviation map", "Colour fitted regions by distance to their surface");
            _showCurv = Check(gd, (int)Id.ShowCurvature, "Curvature map", "Show fillets and feature lines");
            _showPrev = Check(gd, (int)Id.ShowPreview, "Surface preview", "Iso-lines of the fitted surfaces");
            _showMesh = Check(gd, (int)Id.ShowMesh, "Mesh", "Draw the scan");
        }

        protected override void Opened()
        {
            if (Reopening) return;   // same mode, fresh controls: keep the undo start
            _startUndo = S.Regions?.UndoCount ?? 0;
            S.EnsureRegion();
            if (S.Tool == PaintTool.None) Addin.SetToolFromPage(PaintTool.SmartFill);
            // No segmenting on entry and no automatic recalculation (user's choice, 2026-12-04): the groups change only
            // when "Recalculate with these settings" or "Auto Segment the rest" is pressed. Segmenting on entry also
            // rewrote the regions list just as the page appeared, which is where SOLIDWORKS 2026 faulted.
        }

        /// <summary>Segments with the current settings (groups with a SOLIDWORKS feature are kept; undoable).</summary>
        private void Recalculate()
        {
            if (S.Busy) { S.Say("MeshFit is still busy: press Recalculate again when the running job has ended."); return; }
            bool painted = S.Regions != null && S.Regions.Regions.Any(r => r.TriangleCount > 0);
            S.Say(string.Format(CultureInfo.InvariantCulture, "Recalculating the groups: crease {0:0.#}°, fillets up to R {1:0.#} mm, smallest {2} triangles{3}…",
                _angleDeg, S.BlendRadius * 1000, _minTriangles, _classifyOn ? ", fitting each group" : ""));
            Addin.Control?.AutoSegmentRegions(_angleDeg, S.BlendRadius, _minTriangles, _classifyOn, resegment: painted);
        }

        /// <summary>A segmentation setting changed: confirm it; the groups change when the button is pressed.</summary>
        private void SettingChanged(string what) =>
            S.Say(what + ". Click 'Recalculate with these settings' to split the scan again.");

        // ------------------------------------------------------------------ merge regions

        // The tool in use before merge picking switched to Pick Region. It comes back when picking ends, because the
        // Selection Mode options cannot be re-ticked from code and would otherwise show a tool that is not the one in use.
        private PaintTool? _toolBeforeMerge;

        private void StartMergePick()
        {
            if (!S.MergePicking) _toolBeforeMerge = S.Tool;
            S.MergeRegions.Clear();
            if (S.ActiveRegion != null && S.ActiveRegion.TriangleCount > 0) S.MergeRegions.Add(S.ActiveRegion.Id);
            S.MergePicking = true;
            S.PickHandler = ToggleMerge;
            Addin.SetToolFromPage(PaintTool.PickRegion);
            S.RaiseChanged();
            S.Say("Click the regions to merge (click again to unpick), then 'Merge picked regions'.");
        }

        private bool ToggleMerge(Region r)
        {
            if (!S.MergeRegions.Remove(r.Id)) S.MergeRegions.Add(r.Id);
            S.RaiseChanged();
            S.Say($"{MergePicks().Count} region(s) picked to merge.");
            return true;
        }

        /// <summary>The picked regions that still exist and have triangles; picks of regions that are gone are dropped.</summary>
        private List<Region> MergePicks()
        {
            if (S.Regions == null) { S.MergeRegions.Clear(); return new List<Region>(); }
            S.MergeRegions.RemoveWhere(id => { var r = S.Regions.Find(id); return r == null || r.TriangleCount == 0; });
            return S.MergeRegions.Select(id => S.Regions.Find(id)).ToList();
        }

        /// <summary>
        /// Ends merge picking; true when it was on. <paramref name="restoreTool"/> brings back the tool that was in use
        /// before picking started (not when the user has just chosen another one, or the page is closing).
        /// </summary>
        private bool EndMergePick(bool restoreTool)
        {
            bool was = S.MergePicking;
            S.MergePicking = false;
            S.MergeRegions.Clear();
            if (S.PickHandler == ToggleMerge) S.PickHandler = null;
            var tool = _toolBeforeMerge;
            _toolBeforeMerge = null;
            if (was && restoreTool && tool.HasValue && S.Tool == PaintTool.PickRegion && tool.Value != PaintTool.PickRegion)
                Addin.SetToolFromPage(tool.Value);
            if (was) S.RaiseChanged();
            return was;
        }

        private void MergePicked()
        {
            if (S.Busy) { S.Say("MeshFit is still busy: press 'Merge picked regions' again when the running job has ended."); return; }
            var picked = MergePicks();
            if (picked.Count < 2) { S.Say("Pick at least two regions first ('Pick regions to merge', then click them in the view)."); return; }
            var target = picked.OrderByDescending(r => r.TriangleCount).First();
            // Not merged (busy, or an error shown in the task pane status): keep the picks and say nothing over it.
            if (Addin.Control?.MergeRegions(target, picked.Where(r => r != target).ToList()) != true) return;
            EndMergePick(restoreTool: true);
            S.Say($"Merged {picked.Count} regions into '{target.Name}'. Undo splits them again.");
        }

        protected override void Closed(bool ok)
        {
            EndMergePick(restoreTool: false);
            // Only an explicit ✖ rolls back (Design X's Cancel); Esc or opening another page keeps the regions.
            if (CancelledByUser && S.Regions != null && S.Regions.UndoCount > _startUndo)
            {
                while (S.Regions.UndoCount > _startUndo) S.Regions.Undo();
                S.RaiseChanged();
                S.Say("Region Groups cancelled: its changes were undone (Redo brings them back).");
            }
            Addin.SetToolFromPage(PaintTool.None);
        }

        protected override void RefreshControls()
        {
            var regions = S.Regions?.Regions.ToList() ?? new List<Region>();
            double tol = S.FitOptions.Tolerance;
            int painted = regions.Count(r => r.TriangleCount > 0), fitted = regions.Count(r => r.Fit != null);
            int bad = regions.Count(r => r.Fit?.Surface != null && r.Fit.Stats.P95 > tol);
            string totals = $"{painted} regions · {fitted} classified · {regions.Count(r => r.FeatureName != null)} built" + (bad > 0 ? $" · {bad} ⚠" : "");
            string active = S.ActiveRegion != null && S.ActiveRegion.TriangleCount > 0 ? "\nActive: " + RegionLine(S.ActiveRegion, tol) : "";
            string merge = S.MergePicking ? $"\nMerge: {MergePicks().Count} region(s) picked (cyan). Click regions to add or remove them." : "";
            Message(painted == 0
                ? (S.Curvature == null
                    ? "The curvature analysis is still running. Click 'Recalculate with these settings' now to split at creases only, or wait to split at fillets too."
                    : "Set the crease angle, fillet radius and smallest region, then click 'Recalculate with these settings'.")
                : totals + active + merge + "\nPick Region makes a region active; fix it with a selection mode. ✔ keeps the regions, ✖ undoes this session's changes.");
            SetValue(_angle, _angleDeg * Math.PI / 180);
            SetValue(_blend, S.BlendRadius);
            SetValue(_minSize, _minTriangles);
            SetChecked(_classify, _classifyOn);
            foreach (var (id, tool, _, _) in Tools) if (_tools.TryGetValue(id, out var o)) SetChecked(o, S.Tool == tool);
            SetChecked(_remove, S.RemoveMode);
            SetValue(_diameter, S.BrushRadius * 2);
            SetValue(_floodAngle, S.SmartAngleDeg * Math.PI / 180);
            SetChecked(_showDev, S.ShowDeviation);
            SetChecked(_showCurv, S.ShowCurvature);
            SetChecked(_showPrev, S.ShowPreview);
            SetChecked(_showMesh, S.ShowMesh);
        }

        private void RunAutoSegment() =>
            Addin.Control?.AutoSegmentRegions(_angleDeg, S.BlendRadius, _minTriangles, _classifyOn, resegment: false);

        protected override void ButtonPressed(int id)
        {
            switch ((Id)id)
            {
                case Id.AutoSegment: RunAutoSegment(); break;
                case Id.Resegment: Recalculate(); break;
                case Id.MergePick: StartMergePick(); break;
                case Id.MergeDo: MergePicked(); break;
                case Id.MergeClear: EndMergePick(restoreTool: true); S.Say("No region picked to merge; picking has ended. Nothing was changed."); break;
                case Id.New: Addin.Do(Cmd.NewRegion); break;
                case Id.Delete: Addin.DeleteActiveRegion(); break;
                case Id.Extend: Addin.Do(Cmd.FitAndGrow); break;
                case Id.Enlarge: Addin.Do(Cmd.GrowRing); break;
                case Id.Shrink: Addin.Do(Cmd.ShrinkRing); break;
                case Id.FillIslands: Addin.Do(Cmd.FillIslands); break;
                case Id.CleanUp: Addin.Do(Cmd.CleanUp); break;
            }
        }

        protected override void OptionChecked(int id)
        {
            foreach (var (tid, tool, _, _) in Tools)
            {
                if ((int)tid != id) continue;
                // Choosing a selection mode ends merge picking: Pick Region then makes a region active again.
                bool wasPicking = EndMergePick(restoreTool: false);
                Addin.SetToolFromPage(tool);
                if (wasPicking) S.Say("Merge picking ended; nothing was merged.");
            }
        }

        protected override void CheckChanged(int id, bool check)
        {
            switch ((Id)id)
            {
                case Id.Classify: _classifyOn = check; SettingChanged(check ? "Groups will also be fitted" : "Groups will not be fitted"); return;
                case Id.Remove: if (S.RemoveMode == check) return; S.RemoveMode = check; break;
                case Id.ShowDeviation: if (S.ShowDeviation == check) return; S.ShowDeviation = check; break;
                case Id.ShowCurvature: if (S.ShowCurvature == check) return; if (Addin.Control != null) Addin.Control.CurvatureMap = check; break;
                case Id.ShowPreview: if (S.ShowPreview == check) return; S.ShowPreview = check; break;
                case Id.ShowMesh: if (S.ShowMesh == check) return; S.ShowMesh = check; break;
                default: return;
            }
            S.RaiseChanged();
        }

        protected override void NumberChanged(int id, double value)
        {
            if (value <= 0) return;
            switch ((Id)id)
            {
                case Id.Angle: _angleDeg = value * 180 / Math.PI; SettingChanged(string.Format(CultureInfo.InvariantCulture, "Crease angle {0:0.#}°", _angleDeg)); break;
                case Id.Blend: Addin.Control?.SetBlendRadius(value); SettingChanged(string.Format(CultureInfo.InvariantCulture, "Fillets up to R {0:0.#} mm", value * 1000)); break;
                case Id.MinSize: _minTriangles = Math.Max(1, (int)Math.Round(value)); SettingChanged($"Smallest region {_minTriangles} triangles"); break;
                case Id.Diameter: Addin.Control?.SetBrushDiameter(value); break;
                case Id.FloodAngle: Addin.Control?.SetFloodAngle(value * 180 / Math.PI); break;
            }
        }

        /// <summary>One list line: "✔ Hood top · Cylinder R25 · 0.042 mm".</summary>
        internal static string RegionLine(Region r, double tol)
        {
            var inv = CultureInfo.InvariantCulture;
            string mark = r.FeatureName != null ? "✔" : r.Fit?.Surface != null ? (r.Fit.Stats.P95 > tol ? "⚠" : "○") : "·";
            string type;
            switch (r.Fit?.Surface)
            {
                case null: type = r.TriangleCount == 0 ? "empty" : r.Request == FitRequest.Auto ? "not fitted" : r.Request + "?"; break;
                case SphereSurface sp: type = "Sphere R" + (sp.Radius * 1000).ToString("0.###", inv); break;
                case CylinderSurface c: type = "Cylinder R" + (c.Radius * 1000).ToString("0.###", inv); break;
                case ConeSurface co: type = "Cone " + (co.HalfAngle * 180 / Math.PI).ToString("0.##", inv) + "°"; break;
                case TorusSurface t: type = "Torus R" + (t.MajorRadius * 1000).ToString("0.##", inv) + "/r" + (t.MinorRadius * 1000).ToString("0.##", inv); break;
                case var f: type = f.Kind.ToString(); break;
            }
            string dev = r.Fit?.Surface != null ? " · " + (r.Fit.Stats.MaxAbs * 1000).ToString("0.###", inv) + " mm" : "";
            return $"{mark} {r.Name} · {type}{dev}";
        }
    }
}
