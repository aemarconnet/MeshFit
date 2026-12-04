using System;
using System.Collections.Generic;
using System.Linq;
using MeshFit.Core.Fitting;
using MeshFit.Core.Geometry;
using SolidWorks.Interop.sldworks;
using Region = MeshFit.Core.Selection.Region;
using Frame = MeshFit.Core.Geometry.Frame;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Reference geometry from fitted regions: a SOLIDWORKS reference plane for a planar region, a reference axis
    /// through the centre of a cylinder, cone or torus, a sketch point at the centre of a sphere. These capture the
    /// design intent ("core geometry") to model from, instead of a surface patch.
    /// </summary>
    public sealed partial class SwAddin
    {
        internal string CreateReferenceGeometry(IEnumerable<Region> regions, Action<string, double?> progress = null)
        {
            var part = ActivePart ?? throw new InvalidOperationException("Activate a part document to create reference geometry in.");
            var doc = (IModelDoc2)part;
            var log = new List<string>();
            var list = regions.ToList();
            using (var bar = BeginSwProgress("MeshFit: creating reference geometry", list.Count))
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (EscKey.IsDown()) { log.Add("Stopped (Esc)."); break; }
                    progress?.Invoke($"Reference geometry for '{r.Name}' ({i + 1} of {list.Count})", (double)i / list.Count);
                    bar.Update(i, $"MeshFit: reference geometry '{r.Name}' ({i + 1}/{list.Count})");
                    var item = ReferenceGeometry.From(r.Fit?.Surface, Session.RegionPoints(r, 5000), Session.ExtentMargin);
                    if (item == null)
                    {
                        log.Add(r.Fit?.Surface == null ? $"{r.Name}: not fitted" :
                            $"{r.Name}: {r.Fit.Surface.Kind.ToString().ToLowerInvariant()} has no plane, axis or centre — use a surface instead");
                        continue;
                    }
                    try
                    {
                        Guarded.Step($"Reference {item.Kind} for {r.Name}");
                        string made;
                        switch (item.Kind)
                        {
                            case ReferenceKind.Plane: made = CreateReferencePlane(doc, item, r.Name + " Plane"); break;
                            case ReferenceKind.Axis: made = CreateReferenceAxis(doc, item, r.Name + " Axis"); break;
                            default: made = CreateCentrePoint(doc, item, r.Name + " Centre"); break;
                        }
                        Guarded.Step($"Reference done for {r.Name}");
                        log.Add($"{r.Name}: {made} — {item.Describe(1000, "mm")}");
                    }
                    catch (Exception ex) { log.Add($"{r.Name}: FAILED – {ex.Message}"); }
                }
            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();
            Session.RaiseChanged();
            return string.Join(System.Environment.NewLine, log);
        }

        private string CreateReferencePlane(IModelDoc2 doc, ReferenceItem item, string name)
        {
            var plane = CreatePlane(doc, new Frame(item.Origin, item.Direction, item.XAxis), name);
            doc.ClearSelection2(true);
            return plane.Name == name ? $"created plane '{plane.Name}'" : $"lies on '{plane.Name}' (no new plane needed)";
        }

        /// <summary>A 3D sketch line along the axis (hidden afterwards), and a reference axis on that line.</summary>
        private string CreateReferenceAxis(IModelDoc2 doc, ReferenceItem item, string name)
        {
            var sm = doc.SketchManager;
            doc.ClearSelection2(true);
            sm.Insert3DSketch(true);
            bool addToDb = sm.AddToDB;
            sm.AddToDB = true; // exact coordinates, no snapping to nearby geometry
            SketchSegment line;
            try { line = sm.CreateLine(item.Start.X, item.Start.Y, item.Start.Z, item.End.X, item.End.Y, item.End.Z) as SketchSegment; }
            finally { sm.AddToDB = addToDb; sm.Insert3DSketch(true); }
            var sketch = doc.FeatureByPositionReverse(0) as Feature;
            try { if (sketch != null) sketch.Name = name + " line"; } catch { /* duplicate names keep the default */ }
            if (line == null) throw new InvalidOperationException("SOLIDWORKS could not create the axis line.");

            doc.ClearSelection2(true);
            if (!line.Select4(false, null)) throw new InvalidOperationException("Could not select the axis line.");
            if (!doc.InsertAxis2(true)) throw new InvalidOperationException("SOLIDWORKS could not create the reference axis.");
            var axis = doc.FeatureByPositionReverse(0) as Feature;
            Guarded.Quiet("naming a feature", () => { if (axis != null) axis.Name = name; });

            // The axis carries the design intent; hide its helper sketch so only the axis shows.
            try
            {
                doc.ClearSelection2(true);
                if (sketch != null && sketch.Select2(false, 0)) doc.BlankSketch();
            }
            catch { /* cosmetic */ }
            doc.ClearSelection2(true);
            return $"created axis '{axis?.Name ?? name}'";
        }

        /// <summary>A 3D sketch with one point at the sphere's centre.</summary>
        private string CreateCentrePoint(IModelDoc2 doc, ReferenceItem item, string name)
        {
            var sm = doc.SketchManager;
            doc.ClearSelection2(true);
            sm.Insert3DSketch(true);
            bool addToDb = sm.AddToDB;
            sm.AddToDB = true;
            try { sm.CreatePoint(item.Origin.X, item.Origin.Y, item.Origin.Z); }
            finally { sm.AddToDB = addToDb; sm.Insert3DSketch(true); }
            var sketch = doc.FeatureByPositionReverse(0) as Feature;
            Guarded.Quiet("naming a feature", () => { if (sketch != null) sketch.Name = name; });
            doc.ClearSelection2(true);
            return $"created centre point sketch '{sketch?.Name ?? name}'";
        }
    }
}
