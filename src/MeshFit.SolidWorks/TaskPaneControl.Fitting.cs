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
    /// <summary>Task pane: mesh loading, fitting and Fit + grow.</summary>
    internal sealed partial class TaskPaneControl
    {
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
    }
}
