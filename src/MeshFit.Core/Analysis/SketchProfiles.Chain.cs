using System;
using System.Collections.Generic;
using System.Linq;
using MeshFit.Core.Fitting;
using MeshFit.Core.Geometry;

namespace MeshFit.Core.Analysis
{
    public static partial class SketchProfiles
    {
        /// <summary>
        /// Fits one connected chain of lines and arcs to a noisy 2D point band (a collapsed extrusion or revolution).
        /// <para>
        /// Every point of the band gets a position along the band's centre line. A layout (the kind of each
        /// segment and where along the centre line one segment hands over to the next) then fixes which points
        /// each segment owns. All carriers (lines, circles) are fitted together by least squares, with joints
        /// that look tangent held exactly tangent. Joints are computed from the carriers (tangent point or
        /// intersection), so consecutive segments share their end point exactly and arc ends sit exactly on
        /// their circle. Finally the layout is reduced to the fewest segments that stay within tolerance
        /// (lines preferred to arcs).
        /// </para>
        /// </summary>
        /// <summary>Diagnostics for tests: each decision of the chain fitter.</summary>
        internal static Action<string> ChainTrace;

        private sealed class ChainFitter
        {
            // ---- Tuning (all relative to the tolerance or the profile size). Change here, then run ExtrusionChainTests.
            private const double TangentDegrees = 12;
            /// <summary>The first layout is split until it is within this fraction of the tolerance.</summary>
            private const double InitialTolFraction = 0.5;
            /// <summary>Acceptance measure: this percentile of the point deviations (ignores a few outlier points).</summary>
            private const double QuantileQ = 0.98;
            /// <summary>A simpler layout may raise the RMS to this many times the current one (and up to half the tolerance).</summary>
            private const double RmsGrowth = 1.5, RmsTolFraction = 0.5;
            /// <summary>Break refinement stops when Q gets this much worse than allowed.</summary>
            private const double RefineSlack = 1.02;
            /// <summary>An arc whose radius is larger than this many times the profile size is fitted as a line.</summary>
            private const double MaxArcRadiusScale = 50;
            /// <summary>A line shorter than this share of the profile may be absorbed by a whole circle.</summary>
            private const double WholeCircleLineShare = 0.1;
            /// <summary>Two neighbouring arcs closer than this share of the smaller radius (centres and radii) are one circle.</summary>
            private const double SameCircleShare = 0.05;
            private readonly List<(double x, double y)> _path;
            private readonly double[] _s;
            private readonly double _len, _tol, _scale;
            private readonly bool _closed;
            private readonly double[] _px, _py, _pu;

            private sealed class Layout
            {
                public List<bool> Arc = new List<bool>();
                /// <summary>Open: the S−1 hand-over positions. Closed: S start positions, increasing, all within Br[0] + L.</summary>
                public List<double> Br = new List<double>();
                public int Count => Arc.Count;
                public Layout Copy() => new Layout { Arc = new List<bool>(Arc), Br = new List<double>(Br) };
            }

            private sealed class Result
            {
                public Layout Layout;
                public List<ProfileSegment> Segments;
                public bool[] Tangent;      // per joint (closed: joint i is between segment i and i+1 mod S)
                public double Q, Rms, Max;  // 98th percentile, RMS and max deviation of the sample
            }

            // Carriers: a line through P0 with normal (cos θ, sin θ) at offset ρ, or a circle.
            private sealed class Carrier
            {
                public bool Arc;
                public double P0x, P0y, Th, Rho;
                public double Cx, Cy, R;
                public double Nx => Math.Cos(Th);
                public double Ny => Math.Sin(Th);
                public Carrier Copy() => (Carrier)MemberwiseClone();
            }

            public ChainFitter(List<(double x, double y)> path, bool closed, List<(double x, double y)> cloud, double tol, int maxPoints = 6000)
            {
                _path = path; _closed = closed; _tol = tol;
                int m = path.Count;
                _s = new double[m];
                for (int i = 1; i < m; i++) _s[i] = _s[i - 1] + Dist(path[i].x - path[i - 1].x, path[i].y - path[i - 1].y);
                _len = _s[m - 1] + (closed ? Dist(path[0].x - path[m - 1].x, path[0].y - path[m - 1].y) : 0);
                double minX = cloud.Min(p => p.x), maxX = cloud.Max(p => p.x), minY = cloud.Min(p => p.y), maxY = cloud.Max(p => p.y);
                _scale = Math.Max(Dist(maxX - minX, maxY - minY), 1e-12);

                int stride = Math.Max(1, (int)Math.Ceiling(cloud.Count / (double)maxPoints));
                var sample = new List<(double x, double y, double u)>();
                for (int i = 0; i < cloud.Count; i += stride) sample.Add((cloud[i].x, cloud[i].y, ParamOf(cloud[i].x, cloud[i].y)));
                sample.Sort((a, b) => a.u.CompareTo(b.u));
                _px = sample.Select(p => p.x).ToArray();
                _py = sample.Select(p => p.y).ToArray();
                _pu = sample.Select(p => p.u).ToArray();
            }

            /// <summary>Position along the centre line of the point nearest to (x, y).</summary>
            private double ParamOf(double x, double y)
            {
                int m = _path.Count, edges = _closed ? m : m - 1;
                double best = double.MaxValue, bu = 0;
                for (int k = 0; k < edges; k++)
                {
                    var a = _path[k]; var b = _path[(k + 1) % m];
                    double dx = b.x - a.x, dy = b.y - a.y, l2 = dx * dx + dy * dy;
                    double t = l2 > 0 ? Math.Max(0, Math.Min(1, ((x - a.x) * dx + (y - a.y) * dy) / l2)) : 0;
                    double ex = a.x + t * dx - x, ey = a.y + t * dy - y, d2 = ex * ex + ey * ey;
                    if (d2 < best) { best = d2; bu = _s[k] + t * Math.Sqrt(l2); }
                }
                return bu;
            }

            /// <summary>Point of the centre line at position u.</summary>
            private (double x, double y) PathAt(double u)
            {
                int m = _path.Count;
                if (_closed) { u %= _len; if (u < 0) u += _len; }
                else u = Math.Max(0, Math.Min(_s[m - 1], u));
                for (int k = 0; k < (_closed ? m : m - 1); k++)
                {
                    double s1 = k + 1 < m ? _s[k + 1] : _len;
                    if (u <= s1 || k == (_closed ? m : m - 1) - 1)
                    {
                        var a = _path[k]; var b = _path[(k + 1) % m];
                        double t = s1 > _s[k] ? (u - _s[k]) / (s1 - _s[k]) : 0;
                        t = Math.Max(0, Math.Min(1, t));
                        return (a.x + t * (b.x - a.x), a.y + t * (b.y - a.y));
                    }
                }
                return _path[m - 1];
            }

            // ------------------------------------------------------------------ main

            public List<ProfileSegment> Fit(out bool[] tangentToNext)
            {
                tangentToNext = null;
                var start = InitialLayout(InitialTolFraction * _tol);
                ChainTrace?.Invoke("initial " + (start == null ? "none" : Desc(start)));
                if (start == null) return null;
                var cur = FirstBuild(start) ?? FirstBuild(InitialLayout(_tol));
                if (cur == null) return null;
                ChainTrace?.Invoke($"layout {Desc(cur.Layout)} Q {cur.Q:G3}");
                cur = Simplify(cur);
                cur = SplitWorst(cur);
                ChainTrace?.Invoke($"layout {Desc(cur.Layout)} Q {cur.Q:G3}");
                cur = Simplify(cur);
                cur = RefineBreaks(cur);
                cur = PolishTangents(cur);
                cur = PreferWholeCircle(cur);
                tangentToNext = new bool[cur.Segments.Count];
                for (int j = 0; j < cur.Tangent.Length; j++) tangentToNext[j] = cur.Tangent[j];
                return cur.Segments;
            }

            /// <summary>
            /// The first layout that can be built. Tiny pieces of the rough split (typically at a rounded-off corner
            /// of the centre line) have no well-defined carrier; they are dropped, shortest first, until it builds.
            /// </summary>
            private Result FirstBuild(Layout l)
            {
                for (int guard = 0; l != null && guard < 100; guard++)
                {
                    var r = BuildBest(l);
                    if (r != null) return r;
                    int shortest = Enumerable.Range(0, l.Count).OrderBy(i => Length(l, i)).First();
                    l = Remove(l, shortest);
                    ChainTrace?.Invoke("first layout failed, without its shortest piece: " + (l == null ? "none" : Desc(l)));
                }
                return null;
            }

            /// <summary>Fewest lines and arcs along the centre line (dynamic programming), as positions along it.</summary>
            private Layout InitialLayout(double tol)
            {
                var segs = LinesAndArcs(_path, _closed, tol, out var idx);
                if (segs.Count == 0) return null;
                var l = new Layout();
                foreach (var s in segs) l.Arc.Add(s.IsArc);
                // idx: start index of each segment along the path (closed: the final segment ends at path[0] again).
                if (_closed) foreach (int i in idx) l.Br.Add(_s[i]);
                else for (int k = 1; k < idx.Count; k++) l.Br.Add(_s[idx[k]]);
                if (_closed && l.Count < 2) return null;
                return l;
            }

            private bool Better(Result r, Result cur) =>
                r != null && r.Q <= Math.Max(_tol, cur.Q) && r.Rms <= Math.Max(RmsTolFraction * _tol, RmsGrowth * cur.Rms);

            /// <summary>Removes segments, merges neighbours of the same kind and turns arcs into lines while the fit stays within tolerance.</summary>
            private Result Simplify(Result cur)
            {
                for (int round = 0; round < 200; round++)
                {
                    Result next = null;
                    foreach (var cand in Candidates(cur.Layout))
                    {
                        var r = BuildBest(cand);
                        ChainTrace?.Invoke($"  try {Desc(cand)} -> {(r == null ? "failed" : $"Q {r.Q:G3} rms {r.Rms:G3}")}");
                        if (Better(r, cur)) { next = r; break; }
                    }
                    if (next == null) return cur;
                    cur = next;
                }
                return cur;
            }

            private IEnumerable<Layout> Candidates(Layout l)
            {
                int n = l.Count;
                // Shortest segments first: they are the likely leftovers of noise.
                foreach (int i in Enumerable.Range(0, n).OrderBy(i => Length(l, i)))
                {
                    var c = Remove(l, i);
                    if (c != null) yield return c;
                }
                int joints = _closed ? n : n - 1;
                for (int j = 0; j < joints; j++)
                    if (l.Arc[j] == l.Arc[(j + 1) % n])
                    {
                        var c = Merge(l, j);
                        if (c != null) yield return c;
                    }
                for (int i = 0; i < n; i++)
                    if (l.Arc[i])
                    {
                        var c = l.Copy(); c.Arc[i] = false;
                        if (Valid(c)) yield return c;
                    }
            }

            private static string Desc(Layout l) =>
                string.Join(" ", l.Arc.Select((a, i) => (a ? "A" : "L") + (i < l.Br.Count ? "@" + l.Br[i].ToString("0.###") : "")));

            private bool Valid(Layout l) => l.Count >= 1 && (!_closed || (l.Count >= 2 && (l.Count >= 3 || l.Arc.Any(a => a))));

            private (double lo, double hi) Interval(Layout l, int i)
            {
                int n = l.Count;
                if (_closed) return (l.Br[i], i + 1 < n ? l.Br[i + 1] : l.Br[0] + _len);
                return (i == 0 ? double.NegativeInfinity : l.Br[i - 1], i == n - 1 ? double.PositiveInfinity : l.Br[i]);
            }

            private double Length(Layout l, int i)
            {
                var (lo, hi) = Interval(l, i);
                if (double.IsNegativeInfinity(lo)) lo = _pu.Length > 0 ? Math.Min(_pu[0], hi) : 0;
                if (double.IsPositiveInfinity(hi)) hi = _pu.Length > 0 ? Math.Max(_pu[_pu.Length - 1], lo) : 0;
                return hi - lo;
            }

            private static Layout Rotate(Layout l, int k, double len)
            {
                // Segment k becomes segment 0 (closed layouts only).
                int n = l.Count;
                var c = new Layout();
                for (int t = 0; t < n; t++)
                {
                    int i = (k + t) % n;
                    c.Arc.Add(l.Arc[i]);
                    c.Br.Add(l.Br[i] + (i < k ? len : 0));
                }
                // Keep the positions near [0, L) so they do not drift with repeated rotations.
                double shift = Math.Floor(c.Br[0] / len) * len;
                if (shift != 0) for (int t = 0; t < n; t++) c.Br[t] -= shift;
                return c;
            }

            private Layout Remove(Layout l, int i)
            {
                int n = l.Count;
                if (n < 2) return null;
                Layout c;
                if (_closed)
                {
                    if (n < 3) return null;
                    c = Rotate(l, (i - 1 + n) % n, _len);       // removed segment is now index 1
                    double lo = c.Br[1], hi = n > 2 ? c.Br[2] : c.Br[0] + _len;
                    c.Br[2 % n] = 2 % n == 0 ? (lo + hi) / 2 - _len : (lo + hi) / 2;
                    c.Arc.RemoveAt(1); c.Br.RemoveAt(1);
                }
                else
                {
                    c = l.Copy();
                    if (i == 0) c.Br.RemoveAt(0);
                    else if (i == n - 1) c.Br.RemoveAt(n - 2);
                    else { c.Br[i] = (c.Br[i - 1] + c.Br[i]) / 2; c.Br.RemoveAt(i - 1); }
                    c.Arc.RemoveAt(i);
                }
                return Valid(c) ? c : null;
            }

            private Layout Merge(Layout l, int j)
            {
                int n = l.Count;
                if (n < 2) return null;
                Layout c;
                if (_closed)
                {
                    c = Rotate(l, j, _len);                    // joint between segments 0 and 1
                    c.Arc.RemoveAt(1); c.Br.RemoveAt(1);
                }
                else
                {
                    c = l.Copy();
                    c.Arc.RemoveAt(j + 1); c.Br.RemoveAt(j);
                }
                return Valid(c) ? c : null;
            }

            /// <summary>While the fit is out of tolerance, splits the segment holding the worst point there.</summary>
            private Result SplitWorst(Result cur)
            {
                for (int it = 0; it < 12 && cur.Q > _tol; it++)
                {
                    // Worst sample point and the segment owning it.
                    int worst = -1; double wd = -1;
                    for (int k = 0; k < _pu.Length; k++)
                    {
                        double d = cur.Segments.Min(s => DistanceToSegment(s, _px[k], _py[k]));
                        if (d > wd) { wd = d; worst = k; }
                    }
                    if (worst < 0) break;
                    double u = _pu[worst];
                    int i = SegmentOf(cur.Layout, u, out double uu);
                    Result best = null;
                    foreach (var (a, b) in new[] { (false, false), (true, false), (false, true), (true, true) })
                    {
                        var c = cur.Layout.Copy();
                        if (_closed)
                        {
                            c.Arc[i] = a; c.Arc.Insert(i + 1, b); c.Br.Insert(i + 1, uu);
                        }
                        else
                        {
                            c.Arc[i] = a; c.Arc.Insert(i + 1, b); c.Br.Insert(i, uu);
                        }
                        var r = BuildBest(c);
                        if (r != null && (best == null || r.Q < best.Q)) best = r;
                    }
                    if (best == null || best.Q >= cur.Q) break;
                    cur = best;
                }
                return cur;
            }

            private int SegmentOf(Layout l, double u, out double uu)
            {
                int n = l.Count;
                uu = u;
                if (_closed)
                {
                    while (uu < l.Br[0]) uu += _len;
                    while (uu >= l.Br[0] + _len) uu -= _len;
                    for (int i = n - 1; i >= 0; i--) if (uu >= l.Br[i]) return i;
                    return 0;
                }
                for (int i = 0; i < n - 1; i++) if (u < l.Br[i]) return i;
                return n - 1;
            }

            /// <summary>Moves each hand-over position to where the fitted joint actually is, and refits.</summary>
            private Result RefineBreaks(Result cur)
            {
                for (int it = 0; it < 2; it++)
                {
                    var c = cur.Layout.Copy();
                    int n = c.Count;
                    var segs = cur.Segments;
                    if (_closed)
                    {
                        // Segment i starts at the joint (i−1, i).
                        for (int i = 0; i < n; i++) c.Br[i] = ParamOf(segs[i].X0, segs[i].Y0);
                        // Keep the positions increasing around the loop.
                        for (int i = 1; i < n; i++) while (c.Br[i] < c.Br[i - 1]) c.Br[i] += _len;
                        if (c.Br[n - 1] >= c.Br[0] + _len) break;
                    }
                    else
                        for (int i = 0; i < n - 1; i++) c.Br[i] = ParamOf(segs[i].X1, segs[i].Y1);
                    if (!_closed && c.Br.Zip(c.Br.Skip(1), (a, b) => b > a).Any(ok => !ok)) break;
                    var r = BuildBest(c);
                    if (r == null || r.Q > Math.Max(_tol, cur.Q) * RefineSlack) break;
                    cur = r;
                }
                return cur;
            }

            /// <summary>Makes nearly tangent joints exactly tangent where that keeps the fit within tolerance.</summary>
            /// <summary>
            /// A closed loop that came out as one arc plus a sliver of line is a round tube: two half arcs of one
            /// circle are what a designer would sketch.
            /// </summary>
            private Result PreferWholeCircle(Result cur)
            {
                if (!_closed || cur.Segments.Count != 2 || cur.Layout.Arc.Count(a => a) != 1) return cur;
                int line = cur.Layout.Arc.IndexOf(false);
                double total = cur.Segments.Sum(SegmentLength);
                if (SegmentLength(cur.Segments[line]) > WholeCircleLineShare * total) return cur;
                double b0 = cur.Layout.Br[0];
                var l = new Layout { Arc = { true, true }, Br = { b0, b0 + _len / 2 } };
                var r = Build(l, null);
                ChainTrace?.Invoke("whole circle: " + (r == null ? "failed" : $"{Desc(r.Layout)} Q {r.Q:G3}"));
                return r != null && r.Layout.Arc.All(a => a) && r.Q <= Math.Max(_tol, cur.Q) ? r : cur;
            }

            private Result PolishTangents(Result cur)
            {
                var detected = DetectTangents(cur.Layout, FitCarriers(cur.Layout, out _));
                if (detected == null) return cur;
                for (int j = 0; j < detected.Length; j++)
                {
                    if (!detected[j] || cur.Tangent[j]) continue;
                    var mask = (bool[])cur.Tangent.Clone(); mask[j] = true;
                    var r = Build(cur.Layout, mask);
                    if (r != null && r.Q <= Math.Max(_tol, cur.Q)) cur = r;
                }
                return cur;
            }

            private Result BuildBest(Layout l)
            {
                var auto = Build(l, null);
                if (auto != null && auto.Q <= _tol) return auto;
                if (auto != null && !auto.Tangent.Any(t => t)) return auto;
                var none = Build(l, new bool[_closed ? l.Count : Math.Max(0, l.Count - 1)]);
                if (auto == null) return none;
                if (none == null) return auto;
                return none.Q < auto.Q ? none : auto;
            }

            // ------------------------------------------------------------------ one layout → segments

            private List<int>[] Members(Layout l)
            {
                int n = l.Count;
                var mem = new List<int>[n];
                for (int i = 0; i < n; i++) mem[i] = new List<int>();
                for (int k = 0; k < _pu.Length; k++) mem[SegmentOf(l, _pu[k], out _)].Add(k);
                if (_closed)
                    // Order each segment's points along the loop (a segment may wrap around the seam).
                    for (int i = 0; i < n; i++)
                    {
                        double b0 = l.Br[0];
                        mem[i] = mem[i].OrderBy(k => { double u = _pu[k]; while (u < b0) u += _len; return u; }).ToList();
                    }
                return mem;
            }

            /// <summary>Points used to fit each carrier: the segment's points without the hand-over zones.</summary>
            private List<int>[] FitMembers(Layout l, List<int>[] mem)
            {
                int n = l.Count;
                var fit = new List<int>[n];
                for (int i = 0; i < n; i++)
                {
                    var pts = mem[i];
                    int cnt = pts.Count, cut = (int)(0.12 * cnt);
                    bool openStart = !_closed && i == 0, openEnd = !_closed && i == n - 1;
                    int a = openStart ? 0 : cut, b = openEnd ? cnt : cnt - cut;
                    var sel = b - a >= 6 ? pts.GetRange(a, b - a) : pts;
                    int stride = Math.Max(1, sel.Count / 400);
                    fit[i] = stride == 1 ? sel : sel.Where((_, k) => k % stride == 0).ToList();
                }
                return fit;
            }

            private Carrier[] FitCarriers(Layout l, out List<int>[] mem) => FitCarriers(l, out mem, out _);

            private Carrier[] FitCarriers(Layout l, out List<int>[] mem, out int bad)
            {
                mem = Members(l);
                var fit = FitMembers(l, mem);
                int n = l.Count;
                var car = new Carrier[n];
                bad = -1;
                for (int i = 0; i < n; i++)
                {
                    var f = fit[i];
                    if (mem[i].Count < 3 || f.Count < 2) { bad = i; return null; }
                    if (l.Arc[i]) car[i] = FitArcCarrier(f);
                    if (car[i] == null)
                    {
                        // A line, or an "arc" too straight to have a meaningful circle: fit it as a line.
                        l.Arc[i] = false;
                        double mx = f.Average(k => _px[k]), my = f.Average(k => _py[k]), cxx = 0, cxy = 0, cyy = 0;
                        foreach (int k in f) { double dx = _px[k] - mx, dy = _py[k] - my; cxx += dx * dx; cxy += dx * dy; cyy += dy * dy; }
                        double ang = 0.5 * Math.Atan2(2 * cxy, cxx - cyy);   // direction of the line
                        car[i] = new Carrier { P0x = mx, P0y = my, Th = ang + Math.PI / 2, Rho = 0 };
                    }
                }
                return car;
            }

            private Carrier FitArcCarrier(List<int> f)
            {
                if (f.Count < 4) return null;
                if (!AnalyticFitters.FitCircle2D(f.Select(k => _px[k]).ToList(), f.Select(k => _py[k]).ToList(), out double cx, out double cy, out double r))
                    return null;
                var g = FitCircle(f.Select(k => (_px[k], _py[k])).ToList(), cx, cy, r);
                if (!g.HasValue) return null;
                (cx, cy, r) = g.Value;
                if (!(r > 0) || r > MaxArcRadiusScale * _scale || double.IsNaN(cx) || double.IsNaN(cy)) return null;
                return new Carrier { Arc = true, Cx = cx, Cy = cy, R = r };
            }

            private bool[] DetectTangents(Layout l, Carrier[] car)
            {
                if (car == null) return null;
                int n = l.Count, joints = _closed ? n : n - 1;
                var t = new bool[Math.Max(0, joints)];
                double cosT = Math.Cos(TangentDegrees * Math.PI / 180);
                for (int j = 0; j < joints; j++)
                {
                    var a = car[j]; var b = car[(j + 1) % n];
                    if (!a.Arc && !b.Arc) continue;
                    if (a.Arc && b.Arc)
                    {
                        double d = Dist(a.Cx - b.Cx, a.Cy - b.Cy), rmin = Math.Min(a.R, b.R);
                        double miss = Math.Min(Math.Abs(d - (a.R + b.R)), Math.Abs(d - Math.Abs(a.R - b.R)));
                        t[j] = miss <= rmin * (1 - cosT) + 2 * _tol;
                    }
                    else
                    {
                        var ln = a.Arc ? b : a; var ci = a.Arc ? a : b;
                        double dd = Math.Abs((ci.Cx - ln.P0x) * ln.Nx + (ci.Cy - ln.P0y) * ln.Ny - ln.Rho);
                        t[j] = Math.Abs(dd - ci.R) <= ci.R * (1 - cosT) + 2 * _tol;
                    }
                }
                return t;
            }


            private static Result Fail(string why) { ChainTrace?.Invoke("  build rejected: " + why); return null; }

            /// <summary>
            /// Builds a layout. A layout that cannot be built as it is (a piece with too few points, a joint that runs
            /// off, a piece that folds back) is repaired locally: neighbours of the same kind at a bad joint are merged,
            /// otherwise the shorter piece goes. The result carries the layout actually built.
            /// </summary>
            /// <param name="tangentMask">Which joints to hold tangent; null = detect.</param>
            private Result Build(Layout l, bool[] tangentMask)
            {
                bool none = tangentMask != null && !tangentMask.Any(t => t);
                for (int guard = 0; guard < 60 && l != null && Valid(l); guard++)
                {
                    var r = TryBuild(l, tangentMask, out int seg, out int joint);
                    if (r != null || (seg < 0 && joint < 0)) return r;
                    int n = l.Count;
                    if (joint >= 0)
                    {
                        int a = joint, b = (joint + 1) % n;
                        l = l.Arc[a] == l.Arc[b] ? Merge(l, joint) : Remove(l, Length(l, a) <= Length(l, b) ? a : b);
                    }
                    else l = Remove(l, seg);
                    ChainTrace?.Invoke("  repaired to " + (l == null ? "none" : Desc(l)));
                    tangentMask = none && l != null ? new bool[_closed ? l.Count : l.Count - 1] : null;
                }
                return null;
            }

            private Result TryBuild(Layout l, bool[] tangentMask, out int badSeg, out int badJoint)
            {
                badSeg = badJoint = -1;
                if (!Valid(l)) return null;
                l = l.Copy();                                    // FitCarriers may turn a too-straight arc into a line
                int n = l.Count, joints = _closed ? n : n - 1;
                var car = FitCarriers(l, out var mem, out badSeg);
                if (car == null) return Fail($"segment {badSeg} has too few points");
                var tan = tangentMask ?? DetectTangents(l, car);
                if (tan == null) return null;
                var fit = FitMembers(l, mem);
                if (!Solve(car, fit, tan)) return Fail("least squares failed");

                // Joints.
                var J = new (double x, double y)[Math.Max(0, joints)];
                for (int j = 0; j < joints; j++)
                {
                    int a = j, b = (j + 1) % n;
                    var est = PathAt(_closed ? l.Br[b == 0 ? 0 : b] + (b == 0 ? _len : 0) : l.Br[j]);
                    var p = JointOf(car[a], car[b], tan[j], est);
                    if (!p.HasValue) { badJoint = j; return Fail($"joint {j} has no position"); }
                    double far = Math.Max(5 * _tol, 0.5 * Math.Min(Length(l, a), Length(l, b)));
                    if (Dist(p.Value.x - est.x, p.Value.y - est.y) > far) { badJoint = j; return Fail($"joint {j} is {Dist(p.Value.x - est.x, p.Value.y - est.y):G3} from its estimate (limit {far:G3})"); }
                    J[j] = p.Value;
                }

                // Segments.
                var segs = new List<ProfileSegment>(n);
                for (int i = 0; i < n; i++)
                {
                    var c = car[i];
                    var pts = mem[i];
                    (double x, double y) s, e;
                    bool hasStart = _closed || i > 0, hasEnd = _closed || i < n - 1;
                    if (hasStart) s = J[(i - 1 + n) % n]; else s = (double.NaN, 0);
                    if (hasEnd) e = J[i]; else e = (double.NaN, 0);
                    ProfileSegment seg;
                    if (!c.Arc)
                    {
                        // Direction of travel along the line.
                        double dx = -c.Ny, dy = c.Nx;
                        double tFirst = Proj(c, pts[0]), tLast = Proj(c, pts[pts.Count - 1]);
                        if (tLast < tFirst) { dx = -dx; dy = -dy; }
                        double fx = c.P0x + c.Nx * c.Rho, fy = c.P0y + c.Ny * c.Rho;  // a point on the line
                        if (!hasStart)
                        {
                            double tmin = pts.Min(k => (_px[k] - fx) * dx + (_py[k] - fy) * dy);
                            s = (fx + dx * tmin, fy + dy * tmin);
                        }
                        if (!hasEnd)
                        {
                            double tmax = pts.Max(k => (_px[k] - fx) * dx + (_py[k] - fy) * dy);
                            e = (fx + dx * tmax, fy + dy * tmax);
                        }
                        if ((e.x - s.x) * dx + (e.y - s.y) * dy <= 1e-9 * _scale) { badSeg = i; return Fail($"line {i} folds back"); }
                        seg = new ProfileSegment { X0 = s.x, Y0 = s.y, X1 = e.x, Y1 = e.y };
                    }
                    else
                    {
                        // Travel direction from the unwrapped angles of the points in order.
                        var ang = Unwrapped(c, pts);
                        bool ccw = ang[ang.Length - 1] > ang[0];
                        double span = Math.Abs(ang[ang.Length - 1] - ang[0]);
                        if (!hasStart)
                        {
                            double a0 = ccw ? ang.Min() : ang.Max();
                            s = (c.Cx + c.R * Math.Cos(a0), c.Cy + c.R * Math.Sin(a0));
                        }
                        if (!hasEnd)
                        {
                            double a1 = ccw ? ang.Max() : ang.Min();
                            e = (c.Cx + c.R * Math.Cos(a1), c.Cy + c.R * Math.Sin(a1));
                        }
                        seg = new ProfileSegment { IsArc = true, X0 = s.x, Y0 = s.y, X1 = e.x, Y1 = e.y, Cx = c.Cx, Cy = c.Cy, Radius = c.R, CounterClockwise = ccw };
                        Recentre(seg);
                        double sw = Sweep(seg);
                        if (sw > 2 * Math.PI - 1e-3 || sw < 1e-6) { badSeg = i; return Fail($"arc {i} sweeps {sw:G3} rad"); }
                        if (sw > 1.5 * span + 0.35 || sw < 0.5 * span - 0.35) { badSeg = i; return Fail($"arc {i} runs the wrong way round"); }
                    }
                    if (SegmentLength(seg) <= 1e-7 * _scale) { badSeg = i; return Fail($"segment {i} has no length"); }
                    segs.Add(seg);
                }

                // Deviation of the sample.
                var d = new double[_pu.Length];
                double sum2 = 0;
                for (int k = 0; k < d.Length; k++)
                {
                    double best = double.MaxValue;
                    foreach (var sg in segs) best = Math.Min(best, DistanceToSegment(sg, _px[k], _py[k]));
                    d[k] = best; sum2 += best * best;
                }
                var sorted = (double[])d.Clone();
                Array.Sort(sorted);
                return new Result
                {
                    Layout = l, Segments = segs, Tangent = tan,
                    Q = sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(QuantileQ * sorted.Length))],
                    Rms = Math.Sqrt(sum2 / Math.Max(1, d.Length)), Max = sorted.Length == 0 ? 0 : sorted[sorted.Length - 1],
                };
            }

            private double Proj(Carrier c, int k) => (_px[k] - c.P0x) * -c.Ny + (_py[k] - c.P0y) * c.Nx;

            private double[] Unwrapped(Carrier c, List<int> pts)
            {
                var a = new double[pts.Count];
                double prev = 0;
                for (int i = 0; i < pts.Count; i++)
                {
                    double t = Math.Atan2(_py[pts[i]] - c.Cy, _px[pts[i]] - c.Cx);
                    if (i > 0) { while (t - prev > Math.PI) t -= 2 * Math.PI; while (t - prev < -Math.PI) t += 2 * Math.PI; }
                    a[i] = prev = t;
                }
                return a;
            }

            /// <summary>Centre on the perpendicular bisector of the end points, nearest to the fitted centre: both ends exactly on the circle.</summary>
            private static void Recentre(ProfileSegment s)
            {
                double mx = (s.X0 + s.X1) / 2, my = (s.Y0 + s.Y1) / 2, dx = s.X1 - s.X0, dy = s.Y1 - s.Y0, l = Dist(dx, dy);
                if (l < 1e-15) return;
                double wx = -dy / l, wy = dx / l;
                double t = (s.Cx - mx) * wx + (s.Cy - my) * wy;
                s.Cx = mx + t * wx; s.Cy = my + t * wy;
                s.Radius = Dist(s.X0 - s.Cx, s.Y0 - s.Cy);
            }

            private static (double x, double y)? JointOf(Carrier a, Carrier b, bool tangent, (double x, double y) est)
            {
                if (!a.Arc && !b.Arc)
                {
                    // n1·p = n1·P1 + ρ1, n2·p = n2·P2 + ρ2.
                    double c1 = a.Nx * a.P0x + a.Ny * a.P0y + a.Rho, c2 = b.Nx * b.P0x + b.Ny * b.P0y + b.Rho;
                    double det = a.Nx * b.Ny - a.Ny * b.Nx;
                    if (Math.Abs(det) < 1e-9) return null;
                    return ((c1 * b.Ny - c2 * a.Ny) / det, (a.Nx * c2 - b.Nx * c1) / det);
                }
                if (a.Arc && b.Arc)
                {
                    double d = Dist(b.Cx - a.Cx, b.Cy - a.Cy);
                    if (d < 1e-9 * Math.Max(a.R, b.R))
                    {
                        // The same circle: the joint is wherever the hand-over is.
                        double dd = Dist(est.x - a.Cx, est.y - a.Cy);
                        if (dd < 1e-15) return null;
                        return (a.Cx + (est.x - a.Cx) * a.R / dd, a.Cy + (est.y - a.Cy) * a.R / dd);
                    }
                    double ux = (b.Cx - a.Cx) / d, uy = (b.Cy - a.Cy) / d;
                    if (tangent)
                    {
                        bool external = Math.Abs(d - (a.R + b.R)) <= Math.Abs(d - Math.Abs(a.R - b.R));
                        if (external) { double f = a.R / (a.R + b.R) * d; return (a.Cx + ux * f, a.Cy + uy * f); }
                        double sg = a.R >= b.R ? 1 : -1;
                        return (a.Cx + ux * a.R * sg, a.Cy + uy * a.R * sg);
                    }
                    double aa = (a.R * a.R - b.R * b.R + d * d) / (2 * d), h2 = a.R * a.R - aa * aa;
                    if (h2 < 0)
                    {
                        // The circles miss each other: the closest point between them.
                        double f = Math.Max(0, Math.Min(d, aa));
                        return (a.Cx + ux * f, a.Cy + uy * f);
                    }
                    double h = Math.Sqrt(h2), mx = a.Cx + aa * ux, my = a.Cy + aa * uy;
                    var p1 = (x: mx - h * uy, y: my + h * ux); var p2 = (x: mx + h * uy, y: my - h * ux);
                    return Dist(p1.x - est.x, p1.y - est.y) <= Dist(p2.x - est.x, p2.y - est.y) ? p1 : p2;
                }
                var ln = a.Arc ? b : a; var ci = a.Arc ? a : b;
                // Foot of the circle centre on the line: the tangent point.
                double sd = (ci.Cx - ln.P0x) * ln.Nx + (ci.Cy - ln.P0y) * ln.Ny - ln.Rho;
                double fx = ci.Cx - ln.Nx * sd, fy = ci.Cy - ln.Ny * sd;
                double ad = Math.Abs(sd);
                if (tangent || ad >= ci.R) return (fx, fy);
                double hh = Math.Sqrt(ci.R * ci.R - ad * ad), tx = -ln.Ny, ty = ln.Nx;
                var q1 = (x: fx + tx * hh, y: fy + ty * hh); var q2 = (x: fx - tx * hh, y: fy - ty * hh);
                return Dist(q1.x - est.x, q1.y - est.y) <= Dist(q2.x - est.x, q2.y - est.y) ? q1 : q2;
            }

            // ------------------------------------------------------------------ joint least squares

            private sealed class Tie { public int A, B; public bool External, Same; public double Sign; }

            /// <summary>
            /// Levenberg–Marquardt over all carriers at once: point distances, plus the tangent joints as heavily
            /// weighted conditions; then the tangencies are made exact by small moves of the circles.
            /// </summary>
            private bool Solve(Carrier[] car, List<int>[] fit, bool[] tan)
            {
                int n = car.Length;
                var off = new int[n + 1];
                for (int i = 0; i < n; i++) off[i + 1] = off[i] + (car[i].Arc ? 3 : 2);
                int np = off[n];
                var ties = new List<Tie>();
                for (int j = 0; j < tan.Length; j++)
                {
                    if (!tan[j]) continue;
                    int a = j, b = (j + 1) % n;
                    if (!car[a].Arc && !car[b].Arc) continue;
                    var t = new Tie { A = a, B = b };
                    if (car[a].Arc && car[b].Arc)
                    {
                        double d = Dist(car[a].Cx - car[b].Cx, car[a].Cy - car[b].Cy);
                        t.External = Math.Abs(d - (car[a].R + car[b].R)) <= Math.Abs(d - Math.Abs(car[a].R - car[b].R));
                        t.Sign = car[a].R >= car[b].R ? 1 : -1;
                        double rmin = Math.Min(car[a].R, car[b].R);
                        // Internally tangent with nearly equal radii: the touching point is undefined; it is one circle.
                        t.Same = !t.External && Math.Abs(car[a].R - car[b].R) < SameCircleShare * rmin && d < SameCircleShare * rmin;
                    }
                    else
                    {
                        var ln = car[a].Arc ? car[b] : car[a]; var ci = car[a].Arc ? car[a] : car[b];
                        t.Sign = (ci.Cx - ln.P0x) * ln.Nx + (ci.Cy - ln.P0y) * ln.Ny - ln.Rho >= 0 ? 1 : -1;
                    }
                    ties.Add(t);
                }
                int total = fit.Sum(f => f.Count);
                double w = 1e3 * Math.Sqrt(Math.Max(1, total));

                double Cost(Carrier[] c)
                {
                    double s = 0;
                    for (int i = 0; i < n; i++) foreach (int k in fit[i]) { double r = PointRes(c[i], k); s += r * r; }
                    foreach (var t in ties)
                    {
                        if (t.Same)
                        {
                            var a = c[t.A]; var b = c[t.B];
                            s += w * w * ((a.Cx - b.Cx) * (a.Cx - b.Cx) + (a.Cy - b.Cy) * (a.Cy - b.Cy) + (a.R - b.R) * (a.R - b.R));
                            continue;
                        }
                        double g = w * TieRes(c, t); s += g * g;
                    }
                    return s;
                }

                double cost = Cost(car), lambda = 1e-3;
                var A = new double[np, np];
                var gvec = new double[np];
                var row = new (int idx, double v)[6];
                for (int it = 0; it < 40; it++)
                {
                    Array.Clear(A, 0, A.Length); Array.Clear(gvec, 0, gvec.Length);
                    for (int i = 0; i < n; i++)
                    {
                        var c = car[i]; int o = off[i];
                        foreach (int k in fit[i])
                        {
                            int m = PointJac(c, k, o, row, out double r);
                            Accumulate(A, gvec, row, m, r);
                        }
                    }
                    foreach (var t in ties)
                    {
                        if (t.Same)
                        {
                            int oa = off[t.A], ob = off[t.B];
                            for (int q = 0; q < 3; q++)
                            {
                                double diff = q == 0 ? car[t.A].Cx - car[t.B].Cx : q == 1 ? car[t.A].Cy - car[t.B].Cy : car[t.A].R - car[t.B].R;
                                row[0] = (oa + q, w); row[1] = (ob + q, -w);
                                Accumulate(A, gvec, row, 2, w * diff);
                            }
                            continue;
                        }
                        int m = TieJac(car, t, off, row, out double g);
                        for (int q = 0; q < m; q++) row[q].v *= w;
                        Accumulate(A, gvec, row, m, w * g);
                    }
                    bool improved = false;
                    for (int tries = 0; tries < 8; tries++)
                    {
                        var M = (double[,])A.Clone();
                        for (int q = 0; q < np; q++) M[q, q] += lambda * Math.Max(A[q, q], 1e-12);
                        var rhs = gvec.Select(v => -v).ToArray();
                        var delta = LinearAlgebra.SolveSymmetric(M, rhs);
                        if (delta == null) { lambda *= 10; continue; }
                        var trial = Apply(car, off, delta);
                        double tc = Cost(trial);
                        if (tc < cost)
                        {
                            double rel = (cost - tc) / Math.Max(cost, 1e-300);
                            car = CopyInto(car, trial);
                            cost = tc; lambda = Math.Max(lambda / 3, 1e-12); improved = true;
                            if (rel < 1e-12) it = 1000;
                            break;
                        }
                        lambda *= 4;
                    }
                    if (!improved) break;
                }
                foreach (var c in car)
                    if (double.IsNaN(c.Th) || double.IsNaN(c.Rho) || double.IsNaN(c.Cx) || double.IsNaN(c.Cy) || double.IsNaN(c.R) || (c.Arc && !(c.R > 0))) return false;

                // Exact tangency: alternate small moves of the circle centres.
                for (int round = 0; round < 60 && ties.Count > 0; round++)
                {
                    double worst = 0;
                    foreach (var t in ties)
                    {
                        var a = car[t.A]; var b = car[t.B];
                        if (a.Arc && b.Arc)
                        {
                            double d = Dist(b.Cx - a.Cx, b.Cy - a.Cy);
                            double target = t.External ? a.R + b.R : t.Sign * (a.R - b.R);
                            if (t.Same || (!t.External && (target <= 1e-6 * Math.Max(a.R, b.R) || d < 1e-9 * Math.Max(a.R, b.R))))
                            {
                                // Internally tangent with (almost) equal radii: one and the same circle.
                                double cx = (a.Cx + b.Cx) / 2, cy = (a.Cy + b.Cy) / 2, r = (a.R + b.R) / 2;
                                worst = Math.Max(worst, Math.Max(d, Math.Abs(a.R - b.R)));
                                a.Cx = b.Cx = cx; a.Cy = b.Cy = cy; a.R = b.R = r;
                                continue;
                            }
                            if (d < 1e-15 || target <= 0) return false;
                            double ux = (b.Cx - a.Cx) / d, uy = (b.Cy - a.Cy) / d, move = target - d;
                            worst = Math.Max(worst, Math.Abs(move));
                            b.Cx += ux * move / 2; b.Cy += uy * move / 2; a.Cx -= ux * move / 2; a.Cy -= uy * move / 2;
                        }
                        else
                        {
                            var ln = a.Arc ? b : a; var ci = a.Arc ? a : b;
                            double sd = (ci.Cx - ln.P0x) * ln.Nx + (ci.Cy - ln.P0y) * ln.Ny - ln.Rho;
                            double move = t.Sign * ci.R - sd;
                            worst = Math.Max(worst, Math.Abs(move));
                            ci.Cx += ln.Nx * move; ci.Cy += ln.Ny * move;
                        }
                    }
                    if (worst < 1e-13 * _scale) break;
                }
                return true;
            }

            /// <summary>Accepts an LM step: the caller's array holds the solution.</summary>
            private static Carrier[] CopyInto(Carrier[] old, Carrier[] trial)
            {
                Array.Copy(trial, old, old.Length);
                return old;
            }

            private static Carrier[] Apply(Carrier[] car, int[] off, double[] d)
            {
                var r = new Carrier[car.Length];
                for (int i = 0; i < car.Length; i++)
                {
                    var c = car[i].Copy(); int o = off[i];
                    if (c.Arc) { c.Cx += d[o]; c.Cy += d[o + 1]; c.R += d[o + 2]; }
                    else { c.Th += d[o]; c.Rho += d[o + 1]; }
                    r[i] = c;
                }
                return r;
            }

            private static void Accumulate(double[,] A, double[] g, (int idx, double v)[] row, int m, double r)
            {
                for (int a = 0; a < m; a++)
                {
                    g[row[a].idx] += row[a].v * r;
                    for (int b = 0; b < m; b++) A[row[a].idx, row[b].idx] += row[a].v * row[b].v;
                }
            }

            private double PointRes(Carrier c, int k)
            {
                if (c.Arc) return Dist(_px[k] - c.Cx, _py[k] - c.Cy) - c.R;
                return (_px[k] - c.P0x) * c.Nx + (_py[k] - c.P0y) * c.Ny - c.Rho;
            }

            private int PointJac(Carrier c, int k, int o, (int idx, double v)[] row, out double r)
            {
                if (c.Arc)
                {
                    double dx = _px[k] - c.Cx, dy = _py[k] - c.Cy, d = Math.Max(Dist(dx, dy), 1e-300);
                    r = d - c.R;
                    row[0] = (o, -dx / d); row[1] = (o + 1, -dy / d); row[2] = (o + 2, -1);
                    return 3;
                }
                double px = _px[k] - c.P0x, py = _py[k] - c.P0y;
                r = px * c.Nx + py * c.Ny - c.Rho;
                row[0] = (o, -px * c.Ny + py * c.Nx); row[1] = (o + 1, -1);
                return 2;
            }

            private static double TieRes(Carrier[] car, Tie t)
            {
                var a = car[t.A]; var b = car[t.B];
                if (a.Arc && b.Arc)
                {
                    double d = Dist(b.Cx - a.Cx, b.Cy - a.Cy);
                    return t.External ? d - a.R - b.R : d - t.Sign * (a.R - b.R);
                }
                var ln = a.Arc ? b : a; var ci = a.Arc ? a : b;
                return t.Sign * ((ci.Cx - ln.P0x) * ln.Nx + (ci.Cy - ln.P0y) * ln.Ny - ln.Rho) - ci.R;
            }

            private static int TieJac(Carrier[] car, Tie t, int[] off, (int idx, double v)[] row, out double g)
            {
                var a = car[t.A]; var b = car[t.B];
                g = TieRes(car, t);
                if (a.Arc && b.Arc)
                {
                    double dx = b.Cx - a.Cx, dy = b.Cy - a.Cy, d = Math.Max(Dist(dx, dy), 1e-300);
                    int oa = off[t.A], ob = off[t.B];
                    row[0] = (oa, -dx / d); row[1] = (oa + 1, -dy / d);
                    row[2] = (ob, dx / d); row[3] = (ob + 1, dy / d);
                    if (t.External) { row[4] = (oa + 2, -1); row[5] = (ob + 2, -1); }
                    else { row[4] = (oa + 2, -t.Sign); row[5] = (ob + 2, t.Sign); }
                    return 6;
                }
                int il = a.Arc ? t.B : t.A, ic = a.Arc ? t.A : t.B;
                var ln = car[il]; var ci = car[ic];
                int ol = off[il], oc = off[ic];
                double px = ci.Cx - ln.P0x, py = ci.Cy - ln.P0y;
                row[0] = (ol, t.Sign * (-px * ln.Ny + py * ln.Nx)); row[1] = (ol + 1, -t.Sign);
                row[2] = (oc, t.Sign * ln.Nx); row[3] = (oc + 1, t.Sign * ln.Ny); row[4] = (oc + 2, -1);
                return 5;
            }
        }

        /// <summary>
        /// Last line of defence before SOLIDWORKS: consecutive segments get one shared end point and every arc is
        /// re-centred so both its ends lie exactly on it. Tiny segments (shorter than <paramref name="minLength"/>)
        /// are dropped and their neighbours joined.
        /// </summary>
        public static List<ProfileSegment> Weld(List<ProfileSegment> segs, bool closed, double minLength)
        {
            var list = segs.Select(Clone).ToList();
            // Drop degenerate pieces first.
            for (int i = list.Count - 1; i >= 0 && list.Count > (closed ? 2 : 1); i--)
            {
                if (SegmentLength(list[i]) >= minLength && Dist(list[i].X1 - list[i].X0, list[i].Y1 - list[i].Y0) >= 0.5 * minLength) continue;
                double mx = (list[i].X0 + list[i].X1) / 2, my = (list[i].Y0 + list[i].Y1) / 2;
                int n = list.Count;
                bool hasPrev = closed || i > 0, hasNext = closed || i < n - 1;
                if (hasPrev) { var p = list[(i - 1 + n) % n]; p.X1 = mx; p.Y1 = my; }
                if (hasNext) { var q = list[(i + 1) % n]; q.X0 = mx; q.Y0 = my; }
                list.RemoveAt(i);
            }
            int m = list.Count, joints = closed ? m : m - 1;
            for (int j = 0; j < joints; j++)
            {
                var a = list[j]; var b = list[(j + 1) % m];
                double x = (a.X1 + b.X0) / 2, y = (a.Y1 + b.Y0) / 2;
                a.X1 = b.X0 = x; a.Y1 = b.Y0 = y;
            }
            foreach (var s in list.Where(s => s.IsArc))
            {
                double mx = (s.X0 + s.X1) / 2, my = (s.Y0 + s.Y1) / 2, dx = s.X1 - s.X0, dy = s.Y1 - s.Y0, l = Dist(dx, dy);
                if (l < 1e-15) continue;
                double wx = -dy / l, wy = dx / l, t = (s.Cx - mx) * wx + (s.Cy - my) * wy;
                s.Cx = mx + t * wx; s.Cy = my + t * wy;
                s.Radius = Dist(s.X0 - s.Cx, s.Y0 - s.Cy);
            }
            return list;
        }
    }
}
