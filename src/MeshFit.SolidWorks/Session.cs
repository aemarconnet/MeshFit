using System;
using System.Collections.Generic;
using System.Linq;
using MeshFit.Core.Fitting;
using MeshFit.Core.Geometry;
using MeshFit.Core.Mesh;
using MeshFit.Core.Selection;

namespace MeshFit.SolidWorks
{
    internal enum PaintTool { None, Brush, SmartFill, FillConnected, Fillet, PickRegion, Rectangle, Freehand }

    /// <summary>
    /// All state of one reverse engineering session (mesh, regions, tool settings) plus the painting
    /// logic driven by view mouse events. Independent of WinForms; SOLIDWORKS only supplies pick lines.
    /// Model units are metres (SOLIDWORKS API units).
    /// </summary>
    internal sealed partial class Session
    {
        public TriMesh Mesh { get; private set; }
        public RegionSet Regions { get; private set; }
        /// <summary>Mesh file (or saved copy of a SOLIDWORKS body) and the scale used to bring it to metres.</summary>
        public string MeshPath { get; set; }
        public double MeshScale { get; set; } = 0.001;
        public string MeshDescription { get; private set; }

        public Region ActiveRegion { get; set; }
        public PaintTool Tool { get; set; } = PaintTool.None;
        /// <summary>When set, every tool removes paint instead of adding it (Shift inverts temporarily).</summary>
        public bool RemoveMode { get; set; }
        public double BrushRadius { get; set; } = 0.01;      // m
        public double SmartAngleDeg { get; set; } = 8;        // max dihedral angle for smart fill
        /// <summary>Tools only touch unpainted triangles (add) or the active region's triangles (remove).</summary>
        public bool ActiveRegionOnly { get; set; } = true;
        /// <summary>After a smart fill, enclosed unpainted islands up to this many triangles are filled (0 = off).</summary>
        public int AutoFillIslandLimit { get; set; } = 500;

        public FitOptions FitOptions { get; } = new FitOptions { Tolerance = 0.0002 };
        /// <summary>Clean-geometry settings applied after every fit (model units are metres).</summary>
        public IdealizeOptions Idealize { get; } = new IdealizeOptions();

        // ---- feature (fillet) detection
        /// <summary>Curvature field of the mesh; null until computed (it is computed in the background after loading).</summary>
        public Curvature Curvature { get; set; }
        /// <summary>Neighbourhood size for curvature estimation (m). 0 = automatic.</summary>
        public double FeatureScale { get; set; }
        /// <summary>Blends tighter than this radius (m) count as adjacent features.</summary>
        public double BlendRadius { get; set; } = 0.03;
        /// <summary>Smart fill and growing stop where an adjacent fillet starts.</summary>
        public bool StopAtFillets { get; set; } = true;
        public bool ShowCurvature { get; set; }

        // ---- fillet analysis / accuracy analyzer
        public MeshFit.Core.Analysis.FilletAnalysis LastFillet { get; set; }
        public Region LastFilletRegion { get; set; }
        /// <summary>Result of the last CAD-vs-scan comparison (per scan vertex).</summary>
        public MeshFit.Core.Analysis.CadComparison CadResult { get; set; }
        public bool ShowCadDeviation { get; set; }

        // ---- colour-map ranges (legend handles). NaN = default. Values outside the range are clipped (grey).
        /// <summary>Curvature-map range in 1/m (default 0 … 2 / fillet radius).</summary>
        public double CurvatureLo { get; set; } = double.NaN;
        public double CurvatureHi { get; set; } = double.NaN;
        /// <summary>Accuracy-analyzer range in m (default ± tolerance).</summary>
        public double CadLo { get; set; } = double.NaN;
        public double CadHi { get; set; } = double.NaN;

        public void CurvatureRange(out double lo, out double hi)
        {
            // Default: flat and gently curved areas grey (clipped), fillets and feature lines in colour.
            lo = double.IsNaN(CurvatureLo) ? 0.2 / Math.Max(1e-6, BlendRadius) : CurvatureLo;
            hi = double.IsNaN(CurvatureHi) ? 2 / Math.Max(1e-6, BlendRadius) : CurvatureHi;
            if (hi <= lo) hi = lo + 1e-9;
        }

        public void CadRange(out double lo, out double hi)
        {
            double tol = FitOptions.Tolerance;
            lo = double.IsNaN(CadLo) ? -tol : CadLo;
            hi = double.IsNaN(CadHi) ? tol : CadHi;
            if (hi <= lo) hi = lo + 1e-12;
        }

        /// <summary>SOLIDWORKS zebra stripes are on (tracked so the colour modes can stay exclusive).</summary>
        public bool ZebraOn { get; set; }
        /// <summary>CAD deviation at the cursor (m), when the accuracy view is on.</summary>
        public double? HoverCadDeviation { get; private set; }
        private bool UseFeatures => StopAtFillets && Curvature != null;
        public double ExtentMargin { get; set; } = 0.1;

        public bool ShowMesh { get; set; } = true;
        public bool ShowRegions { get; set; } = true;
        public bool ShowPreview { get; set; } = true;
        public bool ShowDeviation { get; set; }

        /// <summary>A background computation is running; painting is ignored meanwhile.</summary>
        public bool Busy { get; set; }

        // Hover / brush cursor
        public bool HasHover { get; private set; }
        public Vec3 HoverPoint { get; private set; }
        public Vec3 HoverNormal { get; private set; }
        /// <summary>Signed distance from the cursor point to its region's fitted surface (m), when available.</summary>
        public double? HoverDeviation { get; private set; }
        public Region HoverRegion { get; private set; }

        private bool _stroking, _strokeRemove;
        private Vec3? _lastStrokePoint;
        private int _lastStrokeTri = -1;

        /// <summary>Where the previous stroke ended and with which brush radius (anchor for Ctrl+click lines).</summary>
        public Vec3? LastPaintPoint { get; private set; }
        public double LastPaintRadius { get; private set; }
        /// <summary>Ctrl is held: the overlay previews the straight line a Ctrl+click would paint.</summary>
        public bool LinePreview { get; set; }

        /// <summary>Raised when geometry/regions change (overlay must be rebuilt).</summary>
        public event Action Changed;
        /// <summary>Raised when only the cursor moved (cheap redraw).</summary>
        public event Action HoverChanged;
        public event Action<string> Status;

        public bool HasMesh => Mesh != null;

        // ---- placement of the mesh relative to the part origin
        /// <summary>Cumulative rigid placement applied to the mesh since it was loaded (saved in projects).</summary>
        public RigidTransform MeshTransform { get; private set; } = RigidTransform.Identity;
        private readonly Stack<RigidTransform> _placementHistory = new Stack<RigidTransform>();
        public bool CanUndoPlacement => _placementHistory.Count > 0;

        /// <summary>
        /// Moves the mesh (and everything fitted on it) by a rigid transform. Regions keep their triangles,
        /// fitted surfaces move along, so nothing has to be refitted.
        /// </summary>
        public void ApplyPlacement(RigidTransform x, bool record = true)
        {
            if (Mesh == null || x.IsIdentity()) return;
            var moved = Mesh.Transformed(x);
            Mesh = moved;
            PrepareMesh(moved);
            Regions.ReplaceMesh(moved);
            foreach (var r in Regions.Regions) if (r.Fit?.Surface != null) r.Fit.Surface = r.Fit.Surface.Transformed(x);
            foreach (var r in Regions.Regions) if (r.Fit?.Alternatives != null)
                foreach (var a in r.Fit.Alternatives) if (a != r.Fit && a.Surface != null) a.Surface = a.Surface.Transformed(x);
            if (LastPaintPoint.HasValue) LastPaintPoint = x.Apply(LastPaintPoint.Value);
            CadResult = null;        // distances to the CAD changed
            LastFillet = null;
            MeshTransform = x.After(MeshTransform);
            if (record) _placementHistory.Push(x);
            // A mesh taken from a SOLIDWORKS body only moves in MeshFit: show the overlay so it stays visible.
            ShowMesh = true;
            RaiseChanged();
        }

        public void UndoPlacement()
        {
            if (_placementHistory.Count == 0) return;
            ApplyPlacement(_placementHistory.Pop().Inverse(), record: false);
        }

        public void ResetPlacement()
        {
            if (MeshTransform.IsIdentity()) return;
            ApplyPlacement(MeshTransform.Inverse(), record: false);
            _placementHistory.Clear();
        }

        /// <summary>Forgets the mesh, its regions and all analysis results.</summary>
        public void Unload()
        {
            Mesh = null;
            Regions = null;
            ActiveRegion = null;
            Curvature = null;
            CadResult = null;
            ShowCadDeviation = false;
            LastFillet = null;
            LastFilletRegion = null;
            LastPaintPoint = null;
            MeshPath = null;
            MeshDescription = null;
            MeshTransform = RigidTransform.Identity;
            _placementHistory.Clear();
            Tool = PaintTool.None;
            HasHover = false;
            RaiseChanged();
        }
        public bool IsStroking => _stroking;
        /// <summary>Effective remove state for the cursor/brush display.</summary>
        public bool Removing => _stroking ? _strokeRemove : RemoveMode;

        public void SetMesh(TriMesh mesh, string description, RegionSet regions = null)
        {
            Mesh = mesh;
            Curvature = null;
            CadResult = null;
            ShowCadDeviation = false;
            LastFillet = null;
            MeshTransform = RigidTransform.Identity;
            _placementHistory.Clear();
            Regions = regions ?? new RegionSet(mesh);
            // Region ids start again in the new set: picks made for merging would point at other regions.
            MergeRegions.Clear();
            Regions.Changed += (s, e) => RaiseChanged();
            ActiveRegion = Regions.Regions.FirstOrDefault() ?? Regions.AddRegion();
            MeshDescription = description;
            BrushRadius = Math.Max(mesh.AverageEdgeLength * 4, mesh.Bounds.Diagonal / 100);
            PrepareMesh(mesh);
            RaiseChanged();
        }

        public void RaiseChanged() => Changed?.Invoke();

        /// <summary>Builds the mesh search tree on a worker thread (no-op when built or building).</summary>
        public static void PrepareMesh(TriMesh m)
        {
            if (m == null || m.BvhReady) return;
            lock (Preparing) { if (!Preparing.Add(m)) return; }
            System.Threading.Tasks.Task.Run(() =>
            {
                try { _ = m.Bvh; }
                finally { lock (Preparing) Preparing.Remove(m); }
            });
        }
        private static readonly HashSet<TriMesh> Preparing = new HashSet<TriMesh>();
        public void Say(string msg) => Status?.Invoke(msg);

        // ------------------------------------------------------------------ picking

        /// <summary>Front-most triangle on the pick line (dir points toward the viewer).</summary>
        public int Pick(Vec3 linePoint, Vec3 dirTowardViewer, out Vec3 hit)
        {
            hit = linePoint;
            if (Mesh == null) return -1;
            // The search tree is built in the background after loading; never stall SOLIDWORKS waiting for it.
            if (!Mesh.BvhReady) { PrepareMesh(Mesh); Say("Preparing the mesh for picking…"); return -1; }
            var hits = Mesh.Bvh.LineHits(linePoint, dirTowardViewer);
            if (hits.Count == 0) return -1;
            var front = hits[hits.Count - 1];
            hit = linePoint + dirTowardViewer * front.Value;
            return front.Key;
        }

        public void Hover(Vec3 linePoint, Vec3 dir)
        {
            int t = Pick(linePoint, dir, out var hit);
            bool had = HasHover;
            HasHover = t >= 0;
            HoverDeviation = null;
            HoverRegion = null;
            HoverCadDeviation = null;
            if (HasHover)
            {
                HoverPoint = hit;
                HoverNormal = Mesh.FaceNormals[t];
                if (CadResult != null)
                {
                    double sum = 0; int n = 0;
                    for (int k = 0; k < 3; k++) { float d = CadResult.Deviation[Mesh.V(t, k)]; if (!float.IsNaN(d)) { sum += d; n++; } }
                    if (n > 0) HoverCadDeviation = sum / n;
                }
                var r = Regions.Find(Regions.OwnerOf(t));
                if (r?.Fit?.Surface != null)
                {
                    HoverRegion = r;
                    try { HoverDeviation = r.Fit.Surface.Distance(hit); } catch { HoverDeviation = null; }
                }
            }
            if (HasHover || had) HoverChanged?.Invoke();
        }

        /// <summary>
        /// Starts a stroke at the pick line. Returns false when nothing was hit or the tool doesn't paint
        /// (Pick region is handled here directly).
        /// </summary>
        public bool BeginStroke(Vec3 linePoint, Vec3 dir, bool invert)
        {
            if (Mesh == null || Tool == PaintTool.None || Busy) return false;
            int t = Pick(linePoint, dir, out _);
            if (Tool == PaintTool.PickRegion)
            {
                var r = t >= 0 ? Regions.Find(Regions.OwnerOf(t)) : null;
                // An open wizard takes the click: it adds or removes the region from its selection.
                if (r != null && PickHandler != null && PickHandler(r)) return false;
                if (r != null) { ActiveRegion = r; RaiseChanged(); Say("Active region: " + r.Name); }
                return false;
            }
            if (Tool == PaintTool.Rectangle || Tool == PaintTool.Freehand) return false;
            EnsureRegion();
            _strokeRemove = RemoveMode ^ invert;
            _stroking = true;
            _strokeStartCount = ActiveRegion?.TriangleCount ?? 0;
            _lastStrokePoint = null;
            _lastStrokeTri = -1;
            Regions.BeginStroke((_strokeRemove ? "Remove (" : "Paint (") + ToolName(Tool) + ")");
            return true;
        }

        /// <summary>Paints at the pick line with the given brush radius (m). Returns false if the line misses the mesh.</summary>
        public bool StrokeSample(Vec3 linePoint, Vec3 dir, double radius)
        {
            if (!_stroking) return false;
            int t = Pick(linePoint, dir, out var hit);
            if (t < 0) return false;
            StrokeTo(t, hit, radius);
            return true;
        }

        public static string ToolName(PaintTool t) =>
            t == PaintTool.SmartFill ? "smart fill" : t == PaintTool.FillConnected ? "fill shell" :
            t == PaintTool.Fillet ? "fillet select" : t == PaintTool.Freehand ? "freehand selection" :
            t == PaintTool.Rectangle ? "rectangle selection" : t.ToString().ToLowerInvariant();

        private int _strokeStartCount;

        public void EndStroke()
        {
            if (!_stroking) return;
            _stroking = false;
            int changed = Math.Abs((ActiveRegion?.TriangleCount ?? 0) - _strokeStartCount);
            if (changed > 200000) MeshFit.SolidWorks.Guarded.Step($"{ToolName(Tool)} stroke changed {changed:N0} triangles");
            if (_lastStrokePoint.HasValue) { LastPaintPoint = _lastStrokePoint; LastPaintRadius = _lastRadius; }
            _lastStrokePoint = null;
            if (Tool == PaintTool.SmartFill && !_strokeRemove && AutoFillIslandLimit > 0 && ActiveRegion != null)
                PaintTools.FillIslands(Regions, ActiveRegion.Id, AutoFillIslandLimit);
            Regions.EndStroke();
        }

        private double _lastRadius;

        /// <summary>Which triangles a stroke may modify.</summary>
        private bool CanChange(int t)
        {
            int o = Regions.OwnerOf(t);
            if (_strokeRemove) return !ActiveRegionOnly || o == ActiveRegion.Id;
            return !ActiveRegionOnly || o == RegionSet.None || o == ActiveRegion.Id;
        }

        private void StrokeTo(int tri, Vec3 hit, double radius)
        {
            _lastRadius = radius;
            int target = _strokeRemove ? RegionSet.None : ActiveRegion.Id;
            switch (Tool)
            {
                case PaintTool.Brush:
                    // Fill gaps between mouse samples so fast strokes stay continuous.
                    if (_lastStrokePoint.HasValue)
                    {
                        var a = _lastStrokePoint.Value;
                        int steps = (int)Math.Min(50, Math.Floor(a.DistanceTo(hit) / (radius * 0.5)));
                        for (int i = 1; i <= steps; i++)
                        {
                            var p = Vec3.Lerp(a, hit, (double)i / (steps + 1));
                            int t = Mesh.Bvh.Nearest(p, out var c);
                            if (t >= 0) PaintTools.Brush(Regions, t, c, radius, target, CanChange);
                        }
                    }
                    PaintTools.Brush(Regions, tri, hit, radius, target, CanChange);
                    break;

                case PaintTool.SmartFill:
                    // Dragging keeps filling every new smooth patch the cursor passes over.
                    if (tri == _lastStrokeTri || Regions.OwnerOf(tri) == target) break;
                    if (_strokeRemove) PaintTools.RemoveSmooth(Regions, tri, SmartAngleDeg, CanChange);
                    else if (CanChange(tri))
                    {
                        // Stop at tangent fillets too (edge angles stay small across them).
                        var stop = UseFeatures
                            ? FeatureTools.IsFeature(Curvature, FeatureTools.SeedBaseline(Mesh, Curvature, tri), BlendRadius)
                            : null;
                        if (stop == null || !stop(tri)) PaintTools.GrowSmooth(Regions, tri, target, SmartAngleDeg, 0, stop);
                    }
                    break;

                case PaintTool.Fillet:
                    if (tri == _lastStrokeTri || Regions.OwnerOf(tri) == target) break;
                    if (Curvature == null) { Say("Curvature is still being computed — try again in a moment."); break; }
                    if (_strokeRemove)
                    {
                        var band = new RegionSet(Mesh);
                        var tmp = band.AddRegion();
                        FeatureTools.SelectFeatureBand(band, tri, tmp.Id, Curvature, BlendRadius, false);
                        foreach (int t in band.TriangleListOf(tmp.Id)) if (Regions.OwnerOf(t) != RegionSet.None && CanChange(t)) Regions.Assign(t, RegionSet.None);
                    }
                    else if (FeatureTools.SelectFeatureBand(Regions, tri, target, Curvature, BlendRadius, ActiveRegionOnly) == 0)
                        Say("No fillet under the cursor (curvature below 1 / blend radius).");
                    break;

                case PaintTool.FillConnected:
                    if (tri == _lastStrokeTri || Regions.OwnerOf(tri) == target) break;
                    if (_strokeRemove) PaintTools.RemoveConnected(Regions, tri, CanChange);
                    else PaintTools.FillConnected(Regions, tri, target);
                    break;
            }
            _lastStrokePoint = hit;
            _lastStrokeTri = tri;
            Regions.UpdateCounts();
            RaiseChanged();
        }

        public Region EnsureRegion()
        {
            if (ActiveRegion == null || !Regions.Regions.Contains(ActiveRegion)) ActiveRegion = Regions.AddRegion();
            return ActiveRegion;
        }

        // ------------------------------------------------------------------ region commands

        public Region NewRegion()
        {
            ActiveRegion = Regions.AddRegion();
            RemoveMode = false;
            RaiseChanged();
            return ActiveRegion;
        }

        public int FillIslands(Region r, int limit = 0)
        {
            Regions.BeginStroke("Fill islands");
            int n = PaintTools.FillIslands(Regions, r.Id, limit);
            Regions.EndStroke();
            return n;
        }

        public int CleanUp(Region r)
        {
            Regions.BeginStroke("Clean up " + r.Name);
            int n = PaintTools.CleanUp(Regions, r.Id);
            Regions.EndStroke();
            return n;
        }

        /// <summary>Replaces the region's triangles with a candidate selection (one undo step).</summary>
        public void ApplyCandidate(Region r, SelectionCandidate c)
        {
            var keep = new HashSet<int>(c.Triangles);
            Regions.BeginStroke("Optimized selection");
            foreach (int t in Regions.TriangleListOf(r.Id)) if (!keep.Contains(t)) Regions.Assign(t, RegionSet.None);
            foreach (int t in c.Triangles)
            {
                int o = Regions.OwnerOf(t);
                if (o == RegionSet.None || o == r.Id) Regions.Assign(t, r.Id);
            }
            r.Fit = c.Fit;
            // Lock the type the candidate was found with, so later refits stay consistent.
            r.Request = (FitRequest)Enum.Parse(typeof(FitRequest), c.Fit.Surface.Kind.ToString());
            Regions.EndStroke();
        }

        public void ClearRegion(Region r)
        {
            Regions.BeginStroke("Clear " + r.Name);
            foreach (int t in Regions.TriangleListOf(r.Id)) Regions.Assign(t, RegionSet.None);
            Regions.EndStroke();
            r.Fit = null;
        }

        public int Ring(Region r, bool grow)
        {
            Regions.BeginStroke(grow ? "Grow ring" : "Shrink ring");
            int n = PaintTools.Dilate(Regions, r.Id, grow);
            Regions.EndStroke();
            return n;
        }

        // ------------------------------------------------------------------ fitting

        /// <summary>
        /// Thread-safe fit: everything it needs is passed in (a snapshot), nothing in the session is read or written.
        /// Used by background jobs; <paramref name="others"/> are the other fitted surfaces for clean geometry.
        /// </summary>
        public static FitResult ComputeFit(TriMesh mesh, List<int> tris, FitOptions options, IdealizeOptions idealize,
                                           IEnumerable<(string name, FittedSurface surface)> others)
        {
            if (tris.Count < 3) throw new InvalidOperationException("The region has no painted triangles.");
            var res = SurfaceFitter.Fit(mesh, tris, options);
            if (idealize.RoundDimensions || idealize.SnapToAxes || idealize.SnapToFeatures || idealize.Tangency)
            {
                idealize.Tolerance = options.Tolerance;
                var pts = mesh.VerticesOf(tris).Select(i => mesh.Vertices[i]).ToArray();
                var ideal = Idealizer.Idealize(res.Surface, pts, others, idealize);
                if (ideal.Applied.Count > 0)
                {
                    res.Surface = ideal.Surface;
                    res.Stats = SurfaceFitter.Evaluate(ideal.Surface, pts, options.Tolerance);
                    res.Constraints = ideal.Applied;
                }
            }
            return res;
        }

        /// <summary>Which unpainted triangles growing may take (excludes adjacent fillets when enabled).</summary>
        private Func<int, bool> GrowAvailable(Region r)
        {
            Func<int, bool> free = t => Regions.OwnerOf(t) == RegionSet.None;
            if (!UseFeatures) return free;
            var feature = FeatureTools.IsFeature(Curvature, Curvature.MedianKMax(Regions.TrianglesOf(r.Id)), BlendRadius);
            return t => free(t) && !feature(t);
        }

        private int Grow(Region r)
        {
            var mask = PaintTools.MaskOf(Regions, r.Id);
            var before = (bool[])mask.Clone();
            MaskOps.GrowToSurface(Mesh, mask, GrowAvailable(r), r.Fit.Surface, FitOptions.Tolerance);
            int n = 0;
            for (int t = 0; t < mask.Length; t++) if (mask[t] && !before[t] && Regions.Assign(t, r.Id)) n++;
            return n;
        }

        public int GrowToSurface(Region r)
        {
            if (r.Fit?.Surface == null) throw new InvalidOperationException($"Fit '{r.Name}' first.");
            Regions.BeginStroke("Grow to surface");
            int n = Grow(r);
            Regions.EndStroke();
            return n;
        }

        /// <summary>Everything Fit + grow needs, copied on the UI thread so the work can run on a worker.</summary>
        public sealed class GrowSnapshot
        {
            public TriMesh Mesh;
            public int[] Owners;
            public int RegionId;
            public string Name;
            public FitOptions Options;
            public IdealizeOptions Idealize;
            public List<(string name, FittedSurface surface)> Others;
            public Curvature Curvature;
            public double BlendRadius;
            public int StartCount;
            public FitResult OldFit;
        }

        public sealed class GrowResult
        {
            public FitResult Fit;
            /// <summary>Triangles that were unpainted in the snapshot and now belong to the region.</summary>
            public List<int> Added = new List<int>();
        }

        /// <summary>UI thread: copies the inputs of <see cref="ComputeFitAndGrow"/>.</summary>
        public GrowSnapshot SnapshotForGrow(Region r)
        {
            int start = r.TriangleCount;
            if (start < 3) start = Regions.TriangleListOf(r.Id).Count;
            if (start < 3) throw new InvalidOperationException($"'{r.Name}' has no painted triangles.");
            var o = FitOptions.Clone();
            o.Request = r.Request;
            return new GrowSnapshot
            {
                Mesh = Mesh, Owners = (int[])Regions.Owners.Clone(), RegionId = r.Id, Name = r.Name,
                Options = o, Idealize = Idealize.Clone(),
                Others = Regions.Regions.Where(x => x != r && x.Fit?.Surface != null).Select(x => (x.Name, x.Fit.Surface)).ToList(),
                Curvature = UseFeatures ? Curvature : null, BlendRadius = BlendRadius, StartCount = start, OldFit = r.Fit
            };
        }

        /// <summary>
        /// Worker thread: fit, grow to everything within tolerance of the fit, refit, until the region stops
        /// growing. Works only on the snapshot (a private copy of the triangle owners); nothing shared is touched.
        /// </summary>
        public static GrowResult ComputeFitAndGrow(GrowSnapshot s, System.Threading.CancellationToken ct = default,
                                                   Action<string, double?> progress = null)
        {
            var owners = s.Owners;
            var mask = new bool[owners.Length];
            var tris = new List<int>();
            for (int t = 0; t < owners.Length; t++) if (owners[t] == s.RegionId) { mask[t] = true; tris.Add(t); }
            var res = new GrowResult();
            for (int pass = 0; pass < 8; pass++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke($"Fit + grow '{s.Name}': fitting (pass {pass + 1})", pass / 8.0);
                res.Fit = ComputeFit(s.Mesh, tris, s.Options, s.Idealize.Clone(), s.Others);
                ct.ThrowIfCancellationRequested();
                progress?.Invoke($"Fit + grow '{s.Name}': growing over the {res.Fit.Surface.Kind.ToString().ToLowerInvariant()} (pass {pass + 1})", (pass + 0.5) / 8);
                Func<int, bool> available = t => owners[t] == RegionSet.None && !mask[t];
                if (s.Curvature != null)
                {
                    var feature = FeatureTools.IsFeature(s.Curvature, s.Curvature.MedianKMax(tris), s.BlendRadius);
                    var free = available;
                    available = t => free(t) && !feature(t);
                }
                var before = (bool[])mask.Clone();
                MaskOps.GrowToSurface(s.Mesh, mask, available, res.Fit.Surface, s.Options.Tolerance);
                int added = 0;
                for (int t = 0; t < mask.Length; t++)
                    if (mask[t] && !before[t]) { tris.Add(t); res.Added.Add(t); added++; }
                if (added <= Math.Max(3, tris.Count / 200)) break;
            }
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"Fit + grow '{s.Name}': final fit", 0.95);
            res.Fit = ComputeFit(s.Mesh, tris, s.Options, s.Idealize.Clone(), s.Others);
            return res;
        }

        /// <summary>
        /// UI thread: applies a Fit + grow result as one undo step. Triangles painted into another region while the
        /// worker ran are left alone.
        /// </summary>
        public string ApplyFitAndGrow(Region r, GrowSnapshot s, GrowResult res)
        {
            if (!Regions.Regions.Contains(r) || !ReferenceEquals(Mesh, s.Mesh)) return $"'{s.Name}' changed while it was growing; nothing applied.";
            Regions.BeginStroke("Fit + grow");
            foreach (int t in res.Added) if (Regions.OwnerOf(t) == RegionSet.None) Regions.Assign(t, r.Id);
            r.Fit = res.Fit;
            Regions.EndStroke();
            return $"{r.Name}: {r.Fit.Surface.Kind}, {s.StartCount:N0} → {r.TriangleCount:N0} triangles, max dev {r.Fit.Stats.MaxAbs * 1000:0.###} mm";
        }

        public int GrowToFillets(Region r)
        {
            RequireCurvature();
            Regions.BeginStroke("Grow to fillets");
            int n = FeatureTools.GrowToFeatures(Regions, r.Id, Curvature, BlendRadius);
            Regions.EndStroke();
            return n;
        }

        public int TrimFillets(Region r)
        {
            RequireCurvature();
            Regions.BeginStroke("Trim fillets");
            int n = FeatureTools.TrimFeatures(Regions, r.Id, Curvature, BlendRadius);
            Regions.EndStroke();
            if (n > 0) r.Fit = null;
            return n;
        }

        public MeshFit.Core.Analysis.FilletAnalysis AnalyzeFillet(Region r)
        {
            var tris = Regions.TriangleListOf(r.Id);
            if (tris.Count < 20) throw new InvalidOperationException($"Select the fillet band into '{r.Name}' first (Fillet tool).");
            LastFillet = MeshFit.Core.Analysis.FilletAnalysis.Analyze(Mesh, tris);
            LastFilletRegion = r;
            return LastFillet;
        }

        private void RequireCurvature()
        {
            if (Curvature == null) throw new InvalidOperationException("Curvature is still being computed — try again in a moment.");
        }

        public Vec3[] RegionPoints(Region r, int max = int.MaxValue)
        {
            var v = Mesh.VerticesOf(Regions.TrianglesOf(r.Id));
            if (v.Length > max)
            {
                double step = (double)v.Length / max;
                v = Enumerable.Range(0, max).Select(i => v[(int)(i * step)]).ToArray();
            }
            return v.Select(i => Mesh.Vertices[i]).ToArray();
        }

        /// <summary>Suggested next step for the guidance banner.</summary>
        public string NextStep()
        {
            if (!HasMesh) return "Load a mesh (Mesh tab), or select a mesh body in the part and click 'Use bodies in part'.";
            var r = ActiveRegion;
            if (r == null || r.TriangleCount == 0)
                return Tool == PaintTool.None
                    ? "① Click 'Paint', then click or drag on the feature you want to reverse engineer."
                    : $"① Paint '{r?.Name}': click/drag. Ctrl+click = straight line, Ctrl/Shift+wheel = size, Shift = remove, Esc = stop.";
            if (r.Fit == null)
                return $"② Click 'Fit + grow': it fits '{r.Name}' and extends it to every triangle on that surface. (Extrude/Revolve also work straight from the paint.)";
            if (r.FeatureName == null)
                return $"③ Max deviation {r.Fit.Stats.MaxAbs * 1000:0.###} mm. Create: Surface ({r.Fit.Surface.Kind}), Extrude or Revolve (sketch of lines + arcs).";
            return $"④ '{r.Name}' is done. Click 'Next ▶' (or right-click → Next feature) for the next feature.";
        }
    }
}
