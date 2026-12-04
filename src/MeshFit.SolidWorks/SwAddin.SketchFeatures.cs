using System;
using System.Collections.Generic;
using System.Linq;
using MeshFit.Core.Analysis;
using MeshFit.Core.Geometry;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Region = MeshFit.Core.Selection.Region;
using Frame = MeshFit.Core.Geometry.Frame;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Builds editable SOLIDWORKS features from a region: a reference plane, a 2D sketch made of lines and
    /// arcs only, and an extruded or revolved surface. The result is checked against the scan and rebuilt
    /// in the other direction if SOLIDWORKS extruded/revolved the wrong way.
    /// </summary>
    public sealed partial class SwAddin
    {
        /// <summary>
        /// A plane or planar face the user chose for the extrusion's sketch (Extrusion Wizard), with its geometry.
        /// </summary>
        internal sealed class SketchPlaneChoice
        {
            public object Entity;      // Feature (reference plane) or Face2
            public Frame Frame;
            public string Name;
        }

        /// <summary>
        /// How far the profile moves along the extrusion direction to lie on the chosen plane; null when the plane is
        /// not square to the extrusion (within 0.5°) or none was chosen.
        /// </summary>
        internal static Vec3? ShiftOnto(ExtrusionProfile p, SketchPlaneChoice on)
        {
            if (on == null) return null;
            Vec3 dir = p.Plane.ZAxis;
            double dn = dir.Dot(on.Frame.ZAxis);
            if (Math.Abs(dn) < Math.Cos(0.5 * Math.PI / 180)) return null;
            return dir * ((on.Frame.Origin - p.Plane.Origin).Dot(on.Frame.ZAxis) / dn);
        }

        internal string CreateExtrudedSurface(Region r, ExtrusionProfile p, Action<string, double?> progress = null, SketchPlaneChoice on = null)
        {
            var doc = RequirePartDoc();
            Vec3 dir = p.Plane.ZAxis, shift = Vec3.Zero;
            Action selectBase;
            if (on != null)
            {
                // The profile is moved along the extrusion direction onto the chosen plane; the extrusion then
                // starts at the offset that brings it back onto the scan.
                double cos = Math.Abs(on.Frame.ZAxis.Dot(dir));
                if (cos < Math.Cos(0.5 * Math.PI / 180))
                    throw new InvalidOperationException($"'{on.Name}' is {Math.Acos(Math.Min(1, cos)) * 180 / Math.PI:0.#}° from square to the extrusion direction. " +
                                                        "Choose a plane perpendicular to it, or leave the sketch plane empty for an automatic one.");
                shift = ShiftOnto(p, on) ?? Vec3.Zero;
                selectBase = () => SelectEntity(on.Entity);
                progress?.Invoke($"Sketching on '{on.Name}'", 0.2);
            }
            else
            {
                progress?.Invoke("Creating the sketch plane", 0.1);
                var plane = CreatePlane(doc, p.Plane, $"{r.Name} sketch plane");
                selectBase = () => plane.Select2(false, 0);
            }
            progress?.Invoke("Sketching lines and arcs", 0.3);
            var sketch = CreateProfileSketch(doc, selectBase, p, $"{r.Name} profile", null, shift);
            progress?.Invoke("Extruding the surface", 0.6);
            double offset = shift.Length;
            // Start at the sketch plane, or at ±offset from it; flip the direction if needed. The first
            // combination whose surface lies on the scan wins.
            var attempts = offset < 1e-7
                ? new[] { (false, 0.0), (true, 0.0) }
                : new[] { (false, offset), (true, offset), (false, -offset), (true, -offset) };
            Feature feat = null;
            for (int i = 0; i < attempts.Length; i++)
            {
                var (reverse, off) = attempts[i];
                doc.ClearSelection2(true);
                sketch.Select2(false, 0);
                int start = off == 0 ? (int)swStartConditions_e.swStartSketchPlane : (int)swStartConditions_e.swStartOffset;
                doc.FeatureManager.FeatureExtruRefSurface3(true, reverse, start, off,
                    (int)swEndConditions_e.swEndCondBlind, (int)swEndConditions_e.swEndCondBlind, p.Depth, 0,
                    false, false, false, false, 0, 0, false, false, false, false, false, false, false, false);
                feat = doc.FeatureByPositionReverse(0) as Feature;
                if (feat == null || feat == sketch)
                {
                    feat = null;
                    if (i == attempts.Length - 1) throw new InvalidOperationException("SOLIDWORKS did not create the extruded surface.");
                    continue;                // e.g. a negative offset SOLIDWORKS refuses: try the next combination
                }
                if (CoversRegion(feat, r)) break;
                if (i == attempts.Length - 1) break;     // keep the last attempt either way
                DeleteFeature(doc, feat);
            }
            string where = on != null ? $" on '{on.Name}'" + (offset >= 1e-7 ? $", starting {offset * 1000:0.###} mm from it" : "") : "";
            return Finish(doc, feat, r, $"{r.Name} extrude", $"extruded surface, depth {p.Depth * 1000:0.###} mm{where}");
        }

        private static void SelectEntity(object e)
        {
            bool ok = e is Feature f ? f.Select2(false, 0) : e is Entity en && en.Select4(false, null);
            if (!ok) throw new InvalidOperationException("Could not select the chosen sketch plane. Select it again.");
        }

        internal string CreateRevolvedSurface(Region r, RevolutionProfile p, Action<string, double?> progress = null)
        {
            var doc = RequirePartDoc();
            progress?.Invoke("Creating the sketch plane through the axis", 0.1);
            var plane = CreatePlane(doc, p.Plane, $"{r.Name} revolve plane");
            progress?.Invoke("Sketching lines, arcs and the axis", 0.3);
            // Centre line along the axis (sketch x = 0), spanning the profile height.
            double y0 = p.Segments.Min(s => Math.Min(s.Y0, s.Y1)), y1 = p.Segments.Max(s => Math.Max(s.Y0, s.Y1));
            double pad = 0.1 * (y1 - y0 + 1e-6);
            SketchSegment centre = null;
            var sketch = CreateProfileSketch(doc, () => plane.Select2(false, 0), p, $"{r.Name} profile", (sm, toSketch) =>
            {
                var a = toSketch(p.To3D(0, y0 - pad)); var b = toSketch(p.To3D(0, y1 + pad));
                centre = sm.CreateCenterLine(a.X, a.Y, 0, b.X, b.Y, 0);
            }, Vec3.Zero);
            string centreName = centre?.GetName();
            progress?.Invoke("Revolving the surface", 0.6);
            bool full = p.Sweep >= 2 * Math.PI - 1e-6;
            Feature feat = null;
            foreach (bool reverse in full ? new[] { false } : new[] { false, true })
            {
                doc.ClearSelection2(true);
                sketch.Select2(false, 0);
                if (centreName != null)
                    doc.Extension.SelectByID2($"{centreName}@{sketch.Name}", "EXTSKETCHSEGMENT", 0, 0, 0, true, 4, null, 0);
                feat = doc.FeatureManager.FeatureRevolve2(true, false, false, false, reverse, false,
                    (int)swEndConditions_e.swEndCondBlind, (int)swEndConditions_e.swEndCondBlind, Math.Min(p.Sweep, 2 * Math.PI), 0,
                    false, false, 0, 0, 0, 0, 0, true, false, true);
                if (feat == null) throw new InvalidOperationException("SOLIDWORKS did not create the revolved surface.");
                if (full || CoversRegion(feat, r)) break;
                if (reverse) break;
                DeleteFeature(doc, feat);
            }
            return Finish(doc, feat, r, $"{r.Name} revolve", $"revolved surface, {p.Sweep * 180 / Math.PI:0.#}°");
        }

        // ------------------------------------------------------------------ helpers

        private IModelDoc2 RequirePartDoc() =>
            (ActivePart as IModelDoc2) ?? throw new InvalidOperationException("Activate the part to build the features in.");

        /// <summary>
        /// A reference plane through the frame's origin with the frame's normal: a standard plane when it
        /// coincides with Front/Top/Right, a plane offset from one of them when it is parallel to it (no helper
        /// sketch: a clean, dimensioned plane), otherwise a plane through three points of a helper 3D sketch.
        /// </summary>
        private Feature CreatePlane(IModelDoc2 doc, Frame f, string name)
        {
            var standards = new[] { ("Front Plane", Vec3.UnitZ), ("Top Plane", Vec3.UnitY), ("Right Plane", Vec3.UnitX) };
            foreach (var (std, n) in standards)
            {
                if (Math.Abs(f.ZAxis.Dot(n)) <= Math.Cos(1e-3)) continue;
                var fe = FindStandardPlane(doc, n);
                if (fe == null) continue;
                double d = f.Origin.Dot(n);
                if (Math.Abs(d) < 1e-7) return fe;
                var off = OffsetPlane(doc, fe, n, d, name);
                if (off != null) return off;
            }
            double l = 0.05;
            var pts = new[] { f.Origin, f.Origin + f.XAxis * l, f.Origin + f.YAxis * l };
            var sm = doc.SketchManager;
            doc.ClearSelection2(true);
            sm.Insert3DSketch(true);
            bool addToDb = sm.AddToDB;
            sm.AddToDB = true;
            var sp = pts.Select(q => sm.CreatePoint(q.X, q.Y, q.Z)).ToArray();
            sm.AddToDB = addToDb;
            sm.Insert3DSketch(true);
            var helper = doc.FeatureByPositionReverse(0) as Feature;
            Guarded.Quiet("naming a feature", () => { helper.Name = name + " points"; });

            doc.ClearSelection2(true);
            var sel = (ISelectionMgr)doc.SelectionManager;
            for (int i = 0; i < 3; i++)
            {
                var data = sel.CreateSelectData();
                data.Mark = i;
                if (sp[i] == null || !sp[i].Select4(true, data))
                    throw new InvalidOperationException("Could not select the helper points for the sketch plane.");
            }
            int c = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident;
            var plane = doc.FeatureManager.InsertRefPlane(c, 0, c, 0, c, 0) as Feature;
            if (plane == null) throw new InvalidOperationException("SOLIDWORKS could not create the sketch plane.");
            Guarded.Quiet("naming a feature", () => { plane.Name = name; });
            doc.ClearSelection2(true);
            return plane;
        }

        /// <summary>
        /// Plane parallel to a standard plane at signed distance <paramref name="d"/> along <paramref name="n"/>.
        /// SOLIDWORKS picks the side itself, so the result is checked and flipped; null if neither side lands.
        /// </summary>
        private Feature OffsetPlane(IModelDoc2 doc, Feature standard, Vec3 n, double d, string name)
        {
            int dist = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance;
            int flip = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip;
            foreach (int c in new[] { dist, dist | flip })
            {
                doc.ClearSelection2(true);
                if (!standard.Select2(false, 0)) return null;
                var plane = doc.FeatureManager.InsertRefPlane(c, Math.Abs(d), 0, 0, 0, 0) as Feature;
                doc.ClearSelection2(true);
                if (plane == null) continue;
                if (TryGetPlane(plane, out var fr, out _, out _) && Math.Abs(fr.Origin.Dot(n) - d) < 1e-6)
                {
                    Guarded.Quiet("naming a feature", () => { plane.Name = name; });
                    return plane;
                }
                DeleteFeature(doc, plane);
            }
            return null;
        }

        private static Feature FindStandardPlane(IModelDoc2 doc, Vec3 normal)
        {
            // The first three reference planes of a part are Front, Top, Right (names are localised).
            var planes = new List<Feature>();
            for (var f = doc.FirstFeature() as Feature; f != null && planes.Count < 3; f = f.GetNextFeature() as Feature)
                if (f.GetTypeName2() == "RefPlane") planes.Add(f);
            int idx = normal.Z != 0 ? 0 : normal.Y != 0 ? 1 : 2;
            return planes.Count == 3 ? planes[idx] : null;
        }

        /// <summary>
        /// Sketch on the selected base with the profile's lines and arcs (model → sketch coordinates via the sketch
        /// transform). <paramref name="shift"/> moves the profile in model space first (onto a chosen plane).
        /// </summary>
        private Feature CreateProfileSketch(IModelDoc2 doc, Action selectBase, SketchProfile p, string name,
                                           Action<SketchManager, Func<Vec3, Vec3>> extra, Vec3 shift)
        {
            var sm = doc.SketchManager;
            doc.ClearSelection2(true);
            selectBase();
            sm.InsertSketch(true);
            var sketch = sm.ActiveSketch ?? throw new InvalidOperationException("Could not open a sketch on the plane.");
            var xf = sketch.ModelToSketchTransform;
            Func<Vec3, Vec3> toSketch = q =>
            {
                var mp = (MathPoint)_math.CreatePoint((q + shift).ToArray());
                var a = (double[])((MathPoint)mp.MultiplyTransform(xf)).ArrayData;
                return new Vec3(a[0], a[1], a[2]);
            };
            bool addToDb = sm.AddToDB, disp = sm.DisplayWhenAdded;
            sm.AddToDB = true;
            sm.DisplayWhenAdded = false;
            try
            {
                Guarded.Step($"Sketching the profile: {p.Segments.Count} segment(s)");
                var made = new List<(SketchSegment seg, ProfileSegment src, Vec3 end)>();
                foreach (var s in p.Segments)
                {
                    var a = toSketch(p.To3D(s.X0, s.Y0));
                    var b = toSketch(p.To3D(s.X1, s.Y1));
                    SketchSegment seg;
                    if (!s.IsArc) seg = sm.CreateLine(a.X, a.Y, 0, b.X, b.Y, 0);
                    else
                    {
                        var c = toSketch(p.To3D(s.Cx, s.Cy));
                        // Direction in sketch coordinates (the sketch may be mirrored relative to the profile frame).
                        double s0 = Math.Atan2(s.Y0 - s.Cy, s.X0 - s.Cx), s1 = Math.Atan2(s.Y1 - s.Cy, s.X1 - s.Cx);
                        double sweep = s.CounterClockwise ? s1 - s0 : s0 - s1;
                        while (sweep <= 0) sweep += 2 * Math.PI;
                        double mid = s0 + (s.CounterClockwise ? 1 : -1) * sweep / 2;
                        var m = toSketch(p.To3D(s.Cx + s.Radius * Math.Cos(mid), s.Cy + s.Radius * Math.Sin(mid)));
                        double cross = (a.X - c.X) * (m.Y - c.Y) - (a.Y - c.Y) * (m.X - c.X);
                        seg = sm.CreateArc(c.X, c.Y, 0, a.X, a.Y, 0, b.X, b.Y, 0, (short)(cross > 0 ? 1 : -1));
                    }
                    if (seg == null) Guarded.Step($"SOLIDWORKS did not create {(s.IsArc ? "an arc" : "a line")} of the profile");
                    made.Add((seg, s, b));
                }

                // One connected chain: coincident end points, tangent where the profile is tangent.
                int merged = 0, tangent = 0, joints = p.Closed ? made.Count : made.Count - 1;
                for (int i = 0; i < joints && made.Count > 1; i++)
                {
                    var cur = made[i]; var next = made[(i + 1) % made.Count];
                    if (cur.seg == null || next.seg == null) continue;
                    var pa = EndPointNear(cur.seg, cur.end);
                    var pb = EndPointNear(next.seg, cur.end);
                    if (pa != null && pb != null) merged += Relate(doc, "sgMERGEPOINTS", pa, pb);
                    if (cur.src.TangentToNext) tangent += Relate(doc, "sgTANGENT", cur.seg, next.seg);
                }
                Guarded.Step($"Profile sketch relations: {merged}/{joints} joints merged, {tangent} tangent");
                extra?.Invoke(sm, toSketch);
            }
            finally
            {
                sm.AddToDB = addToDb;
                sm.DisplayWhenAdded = disp;
                sm.InsertSketch(true);
            }
            var feat = doc.FeatureByPositionReverse(0) as Feature;
            Guarded.Quiet("naming a feature", () => { feat.Name = name; });
            return feat;
        }

        /// <summary>True when the feature's faces pass through the region (median distance well within the tolerance).</summary>
        private bool CoversRegion(Feature feat, Region r)
        {
            if (!(feat.GetFaces() is object[] faces) || faces.Length == 0) return false;
            var pts = Session.RegionPoints(r, 40);
            var d = new List<double>();
            foreach (var q in pts)
            {
                double best = double.MaxValue;
                foreach (Face2 f in faces)
                    if (f.GetClosestPointOn(q.X, q.Y, q.Z) is double[] c && c.Length >= 3)
                        best = Math.Min(best, new Vec3(c[0], c[1], c[2]).DistanceTo(q));
                d.Add(best);
            }
            d.Sort();
            return d[d.Count / 2] < Math.Max(5 * Session.FitOptions.Tolerance, 1e-4);
        }

        private void DeleteFeature(IModelDoc2 doc, Feature f)
        {
            doc.ClearSelection2(true);
            f.Select2(false, 0);
            Session.InternalDelete = true;
            try { doc.Extension.DeleteSelection2(0); }
            finally { Session.InternalDelete = false; }
        }

        private string Finish(IModelDoc2 doc, Feature feat, Region r, string name, string what)
        {
            Guarded.Quiet("naming a feature", () => { feat.Name = name; });
            r.FeatureName = feat.Name;
            r.SurfaceHidden = false;
            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();
            Session.RaiseChanged();
            return $"{r.Name}: {what} — editable sketch '{r.Name} profile'";
        }
    }
}
