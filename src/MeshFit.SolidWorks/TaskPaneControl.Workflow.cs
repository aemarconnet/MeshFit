using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MeshFit.Core.Analysis;
using MeshFit.Core.Fitting;
using MeshFit.Core.Geometry;
using MeshFit.Core.Selection;
using Region = MeshFit.Core.Selection.Region;

namespace MeshFit.SolidWorks
{
    /// <summary>Operations behind the Region Groups mode and the modeling wizards (they reuse the task pane's job runner).</summary>
    internal sealed partial class TaskPaneControl
    {
        private void OpenWizard(WizardKind kind)
        {
            if (!NeedMesh()) return;
            _addin.ShowPage(_addin.Wizard(kind));
        }

        // ------------------------------------------------------------------ settings shared with the pages

        /// <summary>Extrusion directions / revolve axes within this angle of X/Y/Z snap onto the axis.</summary>
        internal double SnapDegrees
        {
            get => (double)_snapDeg.Value;
            set => _snapDeg.Value = Clamp((decimal)value, _snapDeg);
        }

        internal void SetExtendPercent(double pct)
        {
            _margin.Value = Clamp((decimal)pct, _margin);
            ApplyFitSettings();
        }

        internal void SetFreeform(int? controlPointsU, int? controlPointsV, int? smoothingExponent)
        {
            if (controlPointsU.HasValue) _ctrlU.Value = Clamp(controlPointsU.Value, _ctrlU);
            if (controlPointsV.HasValue) _ctrlV.Value = Clamp(controlPointsV.Value, _ctrlV);
            if (smoothingExponent.HasValue) _smoothExp.Value = Clamp(smoothingExponent.Value, _smoothExp);
            ApplyFitSettings();
        }

        // ------------------------------------------------------------------ Region Groups

        /// <summary>Auto Segment classifies at most this many regions (the biggest); the rest are fitted on use.</summary>
        private const int MaxClassifyRegions = 200;

        /// <summary>
        /// Auto Segment (Design X's name): split the unassigned scan into regions at creases and, once the curvature
        /// analysis is ready, at fillets; then optionally classify the biggest new regions by fitting them (Esc cancels).
        /// </summary>
        internal void AutoSegmentRegions(double angleDeg, double blendRadius, int minTriangles, bool classify, bool resegment)
        {
            Guard(() =>
            {
                if (!NeedMesh()) return;
                if (resegment)
                {
                    S.Regions.BeginStroke("Resegment");
                    foreach (var r in S.Regions.Regions.Where(r => r.FeatureName == null).ToList()) S.Regions.RemoveRegion(r);
                    S.Regions.EndStroke();
                    S.RaiseChanged();
                }
                // The segmentation reads a snapshot on a worker thread; the regions are created on the UI thread.
                var mesh = S.Mesh;
                var owners = (int[])S.Regions.Owners.Clone();
                var curvature = S.Curvature;
                PaintTools.Segmentation seg = null;
                Guarded.Step($"Auto Segment start: {mesh.TriangleCount:N0} triangles, curvature {(curvature != null ? "ready" : "not ready")}");
                Run(() =>
                {
                    Report(curvature != null ? "Splitting at creases and fillets" : "Splitting at creases (curvature analysis not ready yet)", null);
                    seg = PaintTools.Segment(mesh, owners, angleDeg, Math.Max(1, minTriangles), curvature, blendRadius, true, Token);
                    return $"{seg.Count} region(s) found.";
                }, background: true, title: "Auto Segment", then: () =>
                {
                    if (S.Mesh != mesh) return;
                    var created = PaintTools.ApplySegmentation(S.Regions, seg);
                    Guarded.Step($"Auto Segment created {created.Count} regions");
                    if (S.ActiveRegion == null || S.ActiveRegion.TriangleCount == 0)
                        S.ActiveRegion = created.OrderByDescending(r => r.TriangleCount).FirstOrDefault() ?? S.ActiveRegion;
                    S.RaiseChanged();
                    SetStatus($"Auto Segment: {created.Count} region(s)" + (curvature == null
                        ? " (creases only; run it again when the curvature analysis is ready to split at fillets)." : "."));
                    if (classify && created.Count > 0)
                    {
                        // Huge scans can give thousands of regions: classify only the biggest ones now. The rest are fitted
                        // when they are used (wizard preview, Create, Fit), so nothing is lost, only deferred.
                        var biggest = created.OrderByDescending(r => r.TriangleCount).Take(MaxClassifyRegions).ToList();
                        int later = created.Count - biggest.Count;
                        FitRegions(biggest,
                            () => SetStatus($"Auto Segment: {created.Count} region(s); {biggest.Count} classified" +
                                            (later > 0 ? $", the {later} smallest are fitted when you use them." : ".") +
                                            " Pick regions for Surface Primitives or the wizards."),
                            classifyOnly: true);
                    }
                });
            });
        }

        /// <summary>
        /// Moves every triangle of <paramref name="others"/> into <paramref name="target"/> (one undo step). False when
        /// nothing was merged (busy, nothing to merge, or an error: the status says which).
        /// </summary>
        internal bool MergeRegions(Region target, List<Region> others)
        {
            bool merged = false;
            Guard(() =>
            {
                others = others?.Where(o => o != null && o != target).ToList();
                if (target == null || others == null || others.Count == 0) return;
                Guarded.Step($"Merge start: {others.Count + 1} regions into '{target.Name}', scan of {S.Mesh?.TriangleCount ?? 0:N0} triangles");
                S.Regions.BeginStroke($"Merge {others.Count + 1} regions into {target.Name}");
                foreach (var other in others)
                {
                    foreach (int t in S.Regions.TriangleListOf(other.Id)) S.Regions.Assign(t, target.Id);
                    S.Regions.RemoveRegion(other);
                }
                S.Regions.EndStroke();
                Guarded.Step($"Merge done: '{target.Name}' now has {target.TriangleCount:N0} triangles");
                target.Fit = null;
                S.ActiveRegion = target;
                S.RaiseChanged();
                SetStatus($"Merged {others.Count + 1} regions into '{target.Name}'. Undo splits them again.");
                merged = true;
            });
            return merged;
        }

        internal void MergeInto(Region target, Region other)
        {
            Guard(() =>
            {
                if (target == null || other == null || target == other) return;
                S.Regions.BeginStroke($"Merge {other.Name} into {target.Name}");
                foreach (int t in S.Regions.TriangleListOf(other.Id)) S.Regions.Assign(t, target.Id);
                S.Regions.RemoveRegion(other);
                S.Regions.EndStroke();
                target.Fit = null;
                S.ActiveRegion = target;
                S.RaiseChanged();
                SetStatus($"Merged into '{target.Name}'. Undo splits them again.");
            });
        }

        // ------------------------------------------------------------------ wizards

        /// <summary>Fits (primitives / Mesh Fit) or traces the profile (extrusion / revolution) and reports the result.</summary>
        internal void WizardPreview(WizardKind kind, List<Region> regions, FitRequest request, Action<string> done,
                                    SwAddin.SketchPlaneChoice sketchOn = null, Vec3? direction = null)
        {
            Guard(() =>
            {
                if (kind == WizardKind.Extrusion || kind == WizardKind.Revolution)
                {
                    PreviewProfile(kind == WizardKind.Revolution, regions, done, sketchOn, direction);
                    return;
                }
                foreach (var r in regions) { r.Request = request; r.Fit = null; }
                FitRegions(regions, () =>
                {
                    S.ShowDeviation = true;
                    UpdateLegendVisibility();
                    S.RaiseChanged();
                    done?.Invoke(Summary(regions));
                });
            });
        }

        /// <summary>Creates the SOLIDWORKS features for the wizard's regions.</summary>
        internal void WizardCreate(WizardKind kind, List<Region> regions, FitRequest request, Action<string> done,
                                   SwAddin.SketchPlaneChoice sketchOn = null, PrimitiveOutput output = PrimitiveOutput.Surface, Vec3? direction = null)
        {
            Guard(() =>
            {
                if (kind == WizardKind.Extrusion || kind == WizardKind.Revolution)
                {
                    CreateSketched(kind == WizardKind.Revolution, autoNext: false,
                        finished: ok => done?.Invoke(ok ? _status.Text : "Not created: " + _status.Text), regions: regions, sketchOn: sketchOn, direction: direction);
                    return;
                }
                foreach (var r in regions.Where(r => r.Request != request || r.Fit == null)) { r.Request = request; r.Fit = null; }
                // Fit on a worker first (big regions would freeze SOLIDWORKS), then create on the UI thread.
                if (!EnsureFitted(regions, ok => WizardCreate(kind, ok, request, done, sketchOn, output))) return;
                string text = "";
                if (output != PrimitiveOutput.Reference)
                {
                    bool ok2 = CreateSurfaces(regions, autoNext: false);
                    if (ok2) _addin.SetSurfacesHidden(regions.Where(r => r.FeatureName != null), false);
                    text = _status.Text;
                }
                if (output != PrimitiveOutput.Surface)
                {
                    CreateReference(regions);
                    text = (text.Length > 0 ? text + "\n" : "") + _status.Text;
                }
                done?.Invoke(text);
            });
        }

        /// <summary>Reference planes / axes / centre points from the regions' fits (fitted first if needed).</summary>
        internal void CreateReference(List<Region> regions)
        {
            regions = regions.Where(r => r.TriangleCount > 0).ToList();
            if (regions.Count == 0) { SetStatus("No painted region to create reference geometry from."); return; }
            ApplyFitSettings();
            if (!EnsureFitted(regions, ok => CreateReference(ok))) return;
            Run(() => { using (_addin.KeepView()) return _addin.CreateReferenceGeometry(regions, Report); }, title: "Creating reference geometry");
            _result.Text = _status.Text;
        }

        // The profile last shown by a wizard preview, and what it was computed from: ✔ creates exactly this one
        // when nothing has changed since (what you see is what you get).
        private SketchProfile _previewProfile;
        private string _previewKey;

        /// <summary>Everything the profile depends on: kind, regions' triangles, tolerance, snap angle and margin.</summary>
        private string ProfileKey(bool revolve, List<int> tris, Vec3? direction = null) =>
            ProfilePreview.Key(revolve, tris, S.FitOptions.Tolerance, (double)_snapDeg.Value, S.ExtentMargin, S.Mesh?.TriangleCount ?? 0) +
            (direction.HasValue && !revolve ? "|dir=" + DirText(direction.Value) : "");

        /// <summary>"(0.000, 0.707, 0.707)": a direction for the wizard message and the log.</summary>
        internal static string DirText(Vec3 d) => string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###}, {2:0.###})", d.X, d.Y, d.Z);

        private void PreviewProfile(bool revolve, List<Region> regions, Action<string> done, SwAddin.SketchPlaneChoice sketchOn, Vec3? direction = null)
        {
            // The wizard shows "Fitting…" until `done` is called: every way out reports.
            if (!NeedMesh()) { done?.Invoke(_status.Text); return; }
            if (regions.Count == 0) { done?.Invoke("Click one or more regions on the scan."); return; }
            ApplyFitSettings();
            var tris = regions.SelectMany(x => S.Regions.TriangleListOf(x.Id)).ToList();
            double tol = S.FitOptions.Tolerance, snap = (double)_snapDeg.Value, margin = S.ExtentMargin;
            var hint = regions[0].Fit?.Surface;
            var mesh = S.Mesh;
            string key = ProfileKey(revolve, tris, direction);
            SketchProfile prof = null;
            Run(() =>
            {
                Report(revolve ? "Finding the axis and the profile" : "Finding the extrusion direction and the profile", null);
                Guarded.Step($"Profile preview: {(revolve ? "revolution" : "extrusion")} of {tris.Count:N0} triangles");
                prof = revolve
                    ? (SketchProfile)SketchProfiles.Revolution(mesh, tris, tol, hint, 2, snap)
                    : SketchProfiles.Extrusion(mesh, tris, tol, margin, snap, direction);
                Guarded.Step("Profile preview: " + prof.Describe(1000, "mm") + (prof.FallbackReason == null ? "" : " — FALLBACK fitter: " + prof.FallbackReason));
                return "Profile: " + prof.Describe(1000, "mm");
            }, background: true, title: revolve ? "Revolution Wizard preview" : "Extrusion Wizard preview", failed: () =>
            {
                // No profile for this input (e.g. a direction the region is not extruded along): the one still drawn
                // on the scan belongs to an earlier direction or selection, so it goes, and the wizard says why.
                S.ClearSketchPreview();
                S.RaiseChanged();
                done?.Invoke("No profile: " + _status.Text);
            }, then: () =>
            {
                _previewProfile = prof;
                _previewKey = key;
                ShowProfilePreview(prof, sketchOn);
                done?.Invoke((prof is ExtrusionProfile ep ? $"Direction {DirText(ep.Direction)}{(direction.HasValue ? " (set)" : " (found)")}, normals off by {Math.Asin(Math.Min(1, ep.DirectionResidual)) * 180 / Math.PI:0.#}°\n" : "") +
                             ProfileReport(prof, tol));
            });
        }

        /// <summary>The profile's text for the wizard's Result box: segments, chain check, feature parameters.</summary>
        private static string ProfileReport(SketchProfile prof, double tol) => ProfilePreview.Report(prof, tol);

        /// <summary>
        /// Draws the profile where its sketch will go: lines yellow, arcs blue, joints as dots (green = tangent,
        /// orange = corner). An extrusion also shows its two end outlines in grey.
        /// </summary>
        private void ShowProfilePreview(SketchProfile prof, SwAddin.SketchPlaneChoice sketchOn)
        {
            S.ClearSketchPreview();
            var p = ProfilePreview.Build(prof, sketchOn?.Frame);
            S.SketchSections.AddRange(p.EndOutlines);
            S.SketchCurves.AddRange(p.Lines);
            S.SketchArcs.AddRange(p.Arcs);
            S.SketchJoints.AddRange(p.Joints);
            S.RaiseChanged();
        }

        private string Summary(List<Region> regions)
        {
            double tol = S.FitOptions.Tolerance;
            var lines = regions.Select(r => RegionGroupsPage.RegionLine(r, tol)).ToList();
            var applied = regions.Where(r => r.Fit?.Constraints != null && r.Fit.Constraints.Count > 0)
                                 .Select(r => $"{r.Name}: {string.Join("; ", r.Fit.Constraints)}").ToList();
            if (applied.Count > 0) lines.Add("Clean: " + string.Join(" | ", applied));
            return string.Join("\n", lines);
        }
    }
}
