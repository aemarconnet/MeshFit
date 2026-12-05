using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using MeshFit.Core.Export;
using MeshFit.Core.Fitting;
using MeshFit.Core.Geometry;
using MeshFit.Core.Selection;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Draws the mesh, painted regions, deviation map, surface previews and the brush cursor with
    /// OpenGL from the model view's BufferSwapNotify callback. Coordinates are model space (metres).
    /// Vertex/colour arrays are rebuilt only when the session reports a change.
    /// </summary>
    internal sealed class OverlayRenderer
    {
        private readonly Session _s;
        private bool _dirty = true;
        private float[] _meshV = new float[0]; private byte[] _meshC = new byte[0];
        private float[] _paintV = new float[0]; private byte[] _paintC = new byte[0];
        private int _paintTris;          // used part of the (reused) paint buffers
        private int _loggedPaint = -1;
        private float[] _lineV = new float[0]; private byte[] _lineC = new byte[0];
        private object _meshBuiltFor;
        private int _meshVersion;
        // The grey/curvature mesh layer is static between rebuilds: compile it once per GL context into a
        // display list instead of streaming millions of vertices from client memory on every frame.
        private readonly Dictionary<IntPtr, (uint list, int version)> _meshLists = new Dictionary<IntPtr, (uint, int)>();
        // The paint layer goes into a display list too, but only once it has stopped changing (two frames drawn with the
        // same paint): while painting it changes every stroke step, and compiling a list each time would be slower.
        private readonly Dictionary<IntPtr, (uint list, int version)> _paintLists = new Dictionary<IntPtr, (uint, int)>();
        private int _paintVersion, _paintDrawnVersion = -1, _paintStableFrames;
        /// <summary>Below this many painted triangles, sending them every frame is cheap: no display list.</summary>
        private const int PaintListMinTriangles = 200000;
        private object _previewMesh;
        // Preview lines per region, valid while the fit and the triangle count are unchanged.
        private readonly Dictionary<int, (FitResult fit, int tris, List<float> v, List<byte> c)> _previewCache =
            new Dictionary<int, (FitResult, int, List<float>, List<byte>)>();

        public OverlayRenderer(Session s)
        {
            _s = s;
            _s.Changed += () => _dirty = true;
        }

        public void Invalidate() => _dirty = true;

        /// <summary>Set after a graphics driver fault: the overlay stays off until the mesh is reloaded.</summary>
        public bool Failed { get; set; }

        /// <summary>The accuracy analyzer result replaces the paint display while it is shown.</summary>
        private bool CadView => _s.ShowCadDeviation && _s.CadResult != null;

        public void Draw(double pixelSize)
        {
            if (!_s.HasMesh) return;
            if (_dirty) { Rebuild(); _dirty = false; }

            Gl.glPushAttrib(Gl.GL_ALL_ATTRIB_BITS);
            Gl.glPushClientAttrib(Gl.GL_CLIENT_ALL_ATTRIB_BITS);
            try
            {
                Gl.glDisable(Gl.GL_LIGHTING);
                Gl.glDisable(Gl.GL_TEXTURE_2D);
                Gl.glDisable(Gl.GL_CULL_FACE);
                Gl.glEnable(Gl.GL_BLEND);
                Gl.glBlendFunc(Gl.GL_SRC_ALPHA, Gl.GL_ONE_MINUS_SRC_ALPHA);
                Gl.glEnable(Gl.GL_DEPTH_TEST);
                Gl.glDepthFunc(Gl.GL_LEQUAL);
                Gl.glEnable(Gl.GL_POLYGON_OFFSET_FILL);

                // Painted regions sit slightly in front of the mesh (and of a SOLIDWORKS mesh body).
                Gl.glPolygonOffset(-1f, -2f);
                if (_s.ShowMesh || _s.ShowCurvature || CadView) DrawMeshLayer();
                Gl.glPolygonOffset(-2f, -4f);
                DrawPaintLayer();

                Gl.glLineWidth(1.5f);
                DrawArrays(Gl.GL_LINES, _lineV, _lineC);
                DrawPolylines(_s.SketchSections, 0x9AA4AA, 1.5f, onTop: false);
                DrawPolylines(_s.SketchCurves, 0xFFC82E, 3f, onTop: true);
                DrawPolylines(_s.SketchArcs, 0x38C8FF, 3f, onTop: true);
                DrawJoints(_s.SketchJoints);
                DrawShapeOutline();
                DrawCursor(pixelSize);
            }
            finally
            {
                Gl.glPopClientAttrib();
                Gl.glPopAttrib();
            }
        }

        private void DrawMeshLayer()
        {
            if (_meshV.Length == 0) return;
            var ctx = Gl.wglGetCurrentContext();
            if (!_meshLists.TryGetValue(ctx, out var entry) || entry.version != _meshVersion)
            {
                if (entry.list != 0) Gl.glDeleteLists(entry.list, 1);
                uint list = Gl.glGenLists(1);
                if (list == 0) { _meshLists.Remove(ctx); DrawArrays(Gl.GL_TRIANGLES, _meshV, _meshC); return; }
                Guarded.Step($"Compiling the mesh display list ({_meshV.Length / 9:N0} triangles)");
                Gl.glNewList(list, Gl.GL_COMPILE);
                DrawArrays(Gl.GL_TRIANGLES, _meshV, _meshC);
                Gl.glEndList();
                Guarded.Step("Mesh display list ready");
                _meshLists[ctx] = (list, _meshVersion);
            }
            Gl.glCallList(_meshLists[ctx].list);
        }

        private void DrawPaintLayer()
        {
            if (_paintTris <= 0) return;
            _paintStableFrames = _paintDrawnVersion == _paintVersion ? _paintStableFrames + 1 : 0;
            _paintDrawnVersion = _paintVersion;
            var ctx = Gl.wglGetCurrentContext();
            bool have = _paintLists.TryGetValue(ctx, out var entry);
            if (have && entry.version == _paintVersion) { Gl.glCallList(entry.list); return; }
            if (_paintTris < PaintListMinTriangles || _paintStableFrames < 2)
            {
                DrawArrays(Gl.GL_TRIANGLES, _paintV, _paintC, _paintTris * 3);
                return;
            }
            if (have && entry.list != 0) Gl.glDeleteLists(entry.list, 1);
            _paintLists.Remove(ctx);
            uint list = Gl.glGenLists(1);
            if (list == 0) { DrawArrays(Gl.GL_TRIANGLES, _paintV, _paintC, _paintTris * 3); return; }
            bool big = _paintTris > 1000000;
            if (big) Guarded.Step($"Compiling the paint display list ({_paintTris:N0} triangles)");
            Gl.glNewList(list, Gl.GL_COMPILE);
            DrawArrays(Gl.GL_TRIANGLES, _paintV, _paintC, _paintTris * 3);
            Gl.glEndList();
            if (big) Guarded.Step("Paint display list ready");
            _paintLists[ctx] = (list, _paintVersion);
            Gl.glCallList(list);
        }

        /// <summary>Largest draw call: big scans are sent to the driver in batches (whole triangles / lines).</summary>
        private const int MaxVerticesPerDraw = 1500000;

        private static void DrawArrays(uint mode, float[] v, byte[] c, int vertices = -1)
        {
            if (vertices < 0) vertices = v.Length / 3;
            // Never let the driver read past either array.
            vertices = Math.Min(vertices, Math.Min(v.Length / 3, c.Length / 4));
            if (vertices <= 0) return;
            var hv = GCHandle.Alloc(v, GCHandleType.Pinned);
            var hc = GCHandle.Alloc(c, GCHandleType.Pinned);
            try
            {
                Gl.glEnableClientState(Gl.GL_VERTEX_ARRAY);
                Gl.glEnableClientState(Gl.GL_COLOR_ARRAY);
                Gl.glVertexPointer(3, Gl.GL_FLOAT, 0, hv.AddrOfPinnedObject());
                Gl.glColorPointer(4, Gl.GL_UNSIGNED_BYTE, 0, hc.AddrOfPinnedObject());
                int unit = mode == Gl.GL_TRIANGLES ? 3 : mode == Gl.GL_LINES ? 2 : 1;
                int step = MaxVerticesPerDraw / unit * unit;
                for (int first = 0; first < vertices; first += step)
                    Gl.glDrawArrays(mode, first, Math.Min(step, vertices - first) / unit * unit);
            }
            finally
            {
                Gl.glDisableClientState(Gl.GL_VERTEX_ARRAY);
                Gl.glDisableClientState(Gl.GL_COLOR_ARRAY);
                hv.Free(); hc.Free();
            }
        }

        private static int Blend(int a, int b) =>
            (((a >> 16 & 0xFF) + (b >> 16 & 0xFF)) / 2 << 16) | (((a >> 8 & 0xFF) + (b >> 8 & 0xFF)) / 2 << 8) | (((a & 0xFF) + (b & 0xFF)) / 2);

        /// <summary>Mesh Sketch preview curves (immediate mode: few hundred points).</summary>
        private static void DrawPolylines(List<Vec3[]> lines, int color, float width, bool onTop)
        {
            if (lines.Count == 0) return;
            if (onTop) Gl.glDisable(Gl.GL_DEPTH_TEST); else Gl.glEnable(Gl.GL_DEPTH_TEST);
            Gl.glLineWidth(width);
            Gl.Color(color, 255);
            foreach (var l in lines)
            {
                Gl.glBegin(Gl.GL_LINE_STRIP);
                foreach (var p in l) Gl.glVertex3d(p.X, p.Y, p.Z);
                Gl.glEnd();
            }
            Gl.glEnable(Gl.GL_DEPTH_TEST);
        }

        /// <summary>Sketch preview joints: green dots where segments meet tangentially, orange at sharp corners.</summary>
        private static void DrawJoints(List<(Vec3 point, bool tangent)> joints)
        {
            if (joints.Count == 0) return;
            Gl.glDisable(Gl.GL_DEPTH_TEST);
            // Dark rim first, then the coloured dot on top.
            Gl.glPointSize(10f);
            Gl.Color(0x202020, 255);
            Gl.glBegin(Gl.GL_POINTS);
            foreach (var (p, _) in joints) Gl.glVertex3d(p.X, p.Y, p.Z);
            Gl.glEnd();
            Gl.glPointSize(7f);
            Gl.glBegin(Gl.GL_POINTS);
            foreach (var (p, tangent) in joints)
            {
                Gl.Color(tangent ? 0x40E060 : 0xFF7A1A, 255);
                Gl.glVertex3d(p.X, p.Y, p.Z);
            }
            Gl.glEnd();
            Gl.glPointSize(1f);
            Gl.glEnable(Gl.GL_DEPTH_TEST);
        }

        /// <summary>Rectangle / Freehand outline while dragging.</summary>
        private void DrawShapeOutline()
        {
            var o = _s.ShapeOutline;
            if (o.Count < 2) return;
            Gl.glDisable(Gl.GL_DEPTH_TEST);
            Gl.glLineWidth(1.5f);
            Gl.Color(_s.Removing || _s.RemoveMode ? 0xFF4040 : 0xFFFFFF, 255);
            Gl.glBegin(Gl.GL_LINE_LOOP);
            foreach (var p in o) Gl.glVertex3d(p.X, p.Y, p.Z);
            Gl.glEnd();
            Gl.glEnable(Gl.GL_DEPTH_TEST);
        }

        private void DrawCursor(double pixelSize)
        {
            if (!_s.HasHover || _s.Tool == PaintTool.None) return;
            var c = _s.HoverPoint;
            var f = Frame.FromAxis(c, _s.HoverNormal);
            bool brush = _s.Tool == PaintTool.Brush;
            double r = brush ? _s.BrushRadius : 8 * pixelSize;
            int color = _s.Removing ? 0xFF4040 : _s.ActiveRegion?.Color ?? 0xFFFFFF;
            Gl.glDisable(Gl.GL_DEPTH_TEST);
            Gl.glLineWidth(2f);
            Gl.Color(color, 255);
            Gl.glBegin(Gl.GL_LINE_LOOP);
            for (int i = 0; i < 48; i++)
            {
                double a = 2 * Math.PI * i / 48;
                var p = f.ToWorld(r * Math.Cos(a), r * Math.Sin(a), 0);
                Gl.glVertex3d(p.X, p.Y, p.Z);
            }
            Gl.glEnd();
            if (_s.Removing)
            {
                // A minus sign inside the cursor marks remove mode.
                var a = f.ToWorld(-0.5 * r, 0, 0); var b = f.ToWorld(0.5 * r, 0, 0);
                Gl.glBegin(Gl.GL_LINES);
                Gl.glVertex3d(a.X, a.Y, a.Z); Gl.glVertex3d(b.X, b.Y, b.Z);
                Gl.glEnd();
            }
            if (_s.LinePreview && _s.LastPaintPoint.HasValue)
            {
                // Ctrl held: preview of the straight stroke a click would paint.
                var a = _s.LastPaintPoint.Value;
                Gl.glLineWidth(1.5f);
                Gl.glBegin(Gl.GL_LINES);
                const int dashes = 24;
                for (int i = 0; i < dashes; i += 2)
                {
                    var p0 = Vec3.Lerp(a, c, (double)i / dashes);
                    var p1 = Vec3.Lerp(a, c, (double)(i + 1) / dashes);
                    Gl.glVertex3d(p0.X, p0.Y, p0.Z); Gl.glVertex3d(p1.X, p1.Y, p1.Z);
                }
                Gl.glEnd();
                Gl.glLineWidth(2f);
            }
            Gl.glBegin(Gl.GL_LINES);
            var n = c + _s.HoverNormal * (r * 0.5);
            Gl.glVertex3d(c.X, c.Y, c.Z); Gl.glVertex3d(n.X, n.Y, n.Z);
            Gl.glEnd();
        }

        private void Rebuild()
        {
            var m = _s.Mesh;
            var set = _s.Regions;
            if (!ReferenceEquals(_previewMesh, m)) { _previewCache.Clear(); _previewMesh = m; }
            int nt = m.TriangleCount;

            // Whole mesh in neutral grey, shaded by a fixed head light on the normal so it reads as 3D.
            // The mesh layer (grey, or the curvature map) only changes with the mesh or the display mode.
            _s.CurvatureRange(out double kLo, out double kHi);
            _s.CadRange(out double dLo, out double dHi);
            var key = (m, _s.ShowCurvature ? _s.Curvature : null, _s.ShowCurvature ? kLo : 0, _s.ShowCurvature ? kHi : 0,
                       CadView ? _s.CadResult : null, CadView ? dLo : 0, CadView ? dHi : 0);
            if ((_s.ShowMesh || _s.ShowCurvature || CadView) && !Equals(_meshBuiltFor, key))
            {
                _meshBuiltFor = key;
                _meshVersion++;
                _meshV = new float[nt * 9]; _meshC = new byte[nt * 12];
                var light = new Vec3(0.3, 0.5, 0.81).Normalized();
                var curv = _s.ShowCurvature ? _s.Curvature : null;
                for (int t = 0; t < nt; t++)
                {
                    PutTri(_meshV, t, m.P(t, 0), m.P(t, 1), m.P(t, 2));
                    double shade = 0.45 + 0.45 * Math.Abs(m.FaceNormals[t].Dot(light));
                    byte r, g, b;
                    if (CadView)
                    {
                        // Per-vertex colours from the CAD comparison (grey = not modelled).
                        for (int k2 = 0; k2 < 3; k2++)
                        {
                            float d = _s.CadResult.Deviation[m.V(t, k2)];
                            // Not modelled, or outside the legend range (ISO clipping): shaded grey.
                            if (!ColorScale.Clip(d, dLo, dHi, out byte cr, out byte cg, out byte cb))
                            {
                                byte gr = (byte)(170 * shade); PutColor(_meshC, t * 3 + k2, gr, gr, gr, 255); continue;
                            }
                            PutColor(_meshC, t * 3 + k2, cr, cg, cb, 255);
                        }
                        continue;
                    }
                    if (curv != null)
                    {
                        // Colour scale across the legend range; outside it (ISO clipping) shaded grey.
                        if (ColorScale.Clip(curv.KMax[t], kLo, kHi, out r, out g, out b))
                        {
                            double sh = 0.55 + 0.45 * shade;
                            r = (byte)(r * sh); g = (byte)(g * sh); b = (byte)(b * sh);
                        }
                        else r = g = b = (byte)(255 * shade);
                    }
                    else r = g = b = (byte)(255 * shade);
                    for (int k2 = 0; k2 < 3; k2++) PutColor(_meshC, t * 3 + k2, r, g, b, 255);
                }
            }

            // Painted triangles: region colour, or the deviation map for every fitted region.
            var regionById = new Dictionary<int, Region>();
            foreach (var r in set.Regions) regionById[r.Id] = r;
            var active = _s.ActiveRegion;
            bool devMap = _s.ShowDeviation;
            double tol = _s.FitOptions.Tolerance;
            int count = 0;
            // In the accuracy view the region colours show only while selecting (the selection must stay visible).
            bool paintOn = _s.ShowRegions && (!CadView || _s.Tool != PaintTool.None);
            if (paintOn) for (int t = 0; t < nt; t++) if (set.OwnerOf(t) != RegionSet.None) count++;
            // Reuse the buffers: on a multi-million-triangle scan they are hundreds of MB, and reallocating them on
            // every change floods the large-object heap.
            if (_paintV.Length < count * 9)
            {
                int cap = (int)Math.Min(nt, Math.Max(count, (long)(count * 1.25)));
                _paintV = new float[cap * 9];
                _paintC = new byte[cap * 12];
            }
            if (Math.Abs(count - _loggedPaint) > 1000000) { _loggedPaint = count; Guarded.Step($"Overlay: {count:N0} painted triangles"); }
            int i = 0;
            for (int t = 0; t < nt && i < count; t++)
            {
                int o = set.OwnerOf(t);
                if (!paintOn || o == RegionSet.None || !regionById.TryGetValue(o, out var reg)) continue;
                PutTri(_paintV, i, m.P(t, 0), m.P(t, 1), m.P(t, 2));
                for (int k = 0; k < 3; k++)
                {
                    if (devMap && reg.Fit?.Surface != null)
                    {
                        double d = VertexDeviation(reg, m.V(t, k)) / tol;
                        DeviationColor(d, out byte r, out byte g, out byte b);
                        PutColor(_paintC, i * 3 + k, r, g, b, 255);
                    }
                    else
                    {
                        byte a = (byte)(o == active?.Id ? 200 : 140);
                        int col = reg.Color;
                        if (_s.WizardActive)
                        {
                            // Wizard input regions light up (blended toward amber); the rest step back.
                            if (_s.WizardRegions.Contains(o)) { col = Blend(col, 0xFFC82E); a = 235; }
                            else a = 60;
                        }
                        else if (_s.MergePicking && _s.MergeRegions.Count > 0)
                        {
                            // Regions picked for merging light up cyan; the rest step back a little.
                            if (_s.MergeRegions.Contains(o)) { col = Blend(col, 0x2ED0FF); a = 235; }
                            else a = 100;
                        }
                        PutColor(_paintC, i * 3 + k, (byte)(col >> 16), (byte)(col >> 8), (byte)col, a);
                    }
                }
                i++;
            }
            _paintTris = i;
            _paintVersion++;

            // Iso-line previews of the fitted surfaces (with hundreds of regions only the ones being worked on).
            var lv = new List<float>();
            var lc = new List<byte>();
            if (_s.ShowPreview)
            {
                bool many = set.Regions.Count(r => r.Fit?.Surface != null) > 40;
                foreach (var r in set.Regions)
                {
                    if (r.Fit?.Surface == null || r.TriangleCount == 0) continue;
                    if (many && r != active && !_s.WizardRegions.Contains(r.Id)) continue;
                    if (!_previewCache.TryGetValue(r.Id, out var cached) || cached.fit != r.Fit || cached.tris != r.TriangleCount)
                    {
                        cached = (r.Fit, r.TriangleCount, new List<float>(), new List<byte>());
                        try { AddIsoLines(r, cached.v, cached.c); } catch { /* preview only */ }
                        _previewCache[r.Id] = cached;
                    }
                    lv.AddRange(cached.v);
                    // Active region's preview in yellow, others in white.
                    int color = r == active ? 0xFFFF00 : 0xFFFFFF;
                    for (int k = 0; k < cached.c.Count; k += 4)
                    {
                        lc.Add((byte)(color >> 16)); lc.Add((byte)(color >> 8)); lc.Add((byte)color); lc.Add(220);
                    }
                }
            }
            _lineV = lv.ToArray();
            _lineC = lc.ToArray();
        }

        private void AddIsoLines(Region r, List<float> v, List<byte> c)
        {
            const int n = 12, seg = 24;
            Func<double, double, Vec3> eval;
            double s0, s1, t0, t1;
            if (r.Fit.Surface is AnalyticSurface a)
            {
                var e = SurfaceExtents.Compute(a, _s.RegionPoints(r, 2000), _s.ExtentMargin);
                eval = a.PointAt; s0 = e.S0; s1 = e.S1; t0 = e.T0; t1 = e.T1;
            }
            else
            {
                var nurbs = NurbsConversion.ToNurbs(r.Fit.Surface, default);
                eval = nurbs.Evaluate; s0 = nurbs.UMin; s1 = nurbs.UMax; t0 = nurbs.VMin; t1 = nurbs.VMax;
            }
            for (int dir = 0; dir < 2; dir++)
                for (int i = 0; i <= n; i++)
                {
                    double fixedP = (double)i / n;
                    Vec3 prev = default;
                    for (int j = 0; j <= seg; j++)
                    {
                        double run = (double)j / seg;
                        double s = dir == 0 ? s0 + (s1 - s0) * fixedP : s0 + (s1 - s0) * run;
                        double t = dir == 0 ? t0 + (t1 - t0) * run : t0 + (t1 - t0) * fixedP;
                        var p = eval(s, t);
                        if (j > 0)
                        {
                            v.Add((float)prev.X); v.Add((float)prev.Y); v.Add((float)prev.Z);
                            v.Add((float)p.X); v.Add((float)p.Y); v.Add((float)p.Z);
                            for (int k = 0; k < 2; k++) { c.Add(255); c.Add(255); c.Add(255); c.Add(220); }
                        }
                        prev = p;
                    }
                }
        }

        // Per-vertex distances to each region's fit, reused across rebuilds while the fit is unchanged.
        private readonly Dictionary<int, (FitResult fit, Dictionary<int, double> d)> _devCache =
            new Dictionary<int, (FitResult, Dictionary<int, double>)>();

        private double VertexDeviation(Region r, int vertex)
        {
            if (!_devCache.TryGetValue(r.Id, out var c) || c.fit != r.Fit)
            {
                c = (r.Fit, new Dictionary<int, double>());
                _devCache[r.Id] = c;
            }
            if (!c.d.TryGetValue(vertex, out double d))
            {
                d = r.Fit.Surface.Distance(_s.Mesh.Vertices[vertex]);
                c.d[vertex] = d;
            }
            return d;
        }

        /// <summary>Blue (-tol) → green (0) → red (+tol); magenta beyond tolerance.</summary>
        private static void DeviationColor(double d, out byte r, out byte g, out byte b)
        {
            if (Math.Abs(d) > 1) { r = 255; g = 0; b = 255; return; }
            if (d < 0) { r = 0; g = (byte)(255 * (1 + d)); b = (byte)(255 * -d); }
            else { r = (byte)(255 * d); g = (byte)(255 * (1 - d)); b = 0; }
        }

        private static void PutTri(float[] a, int i, Vec3 p, Vec3 q, Vec3 r)
        {
            int o = i * 9;
            a[o] = (float)p.X; a[o + 1] = (float)p.Y; a[o + 2] = (float)p.Z;
            a[o + 3] = (float)q.X; a[o + 4] = (float)q.Y; a[o + 5] = (float)q.Z;
            a[o + 6] = (float)r.X; a[o + 7] = (float)r.Y; a[o + 8] = (float)r.Z;
        }

        private static void PutColor(byte[] a, int vertex, byte r, byte g, byte b, byte alpha)
        {
            int o = vertex * 4;
            a[o] = r; a[o + 1] = g; a[o + 2] = b; a[o + 3] = alpha;
        }
    }
}
