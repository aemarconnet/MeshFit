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
    /// <summary>Task pane: the command dispatcher (ribbon, menus, pages), background jobs, Esc and helpers.</summary>
    internal sealed partial class TaskPaneControl
    {
        // ================================================================== commands

        /// <summary>Entry point for buttons, the region menu and the SOLIDWORKS right-click menu.</summary>
        internal void Execute(Cmd c)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => Execute(c))); return; }
            Guard(() =>
            {
                switch (c)
                {
                    case Cmd.ToolBrush: UseTool(PaintTool.Brush); break;
                    case Cmd.ToolSmartFill: UseTool(PaintTool.SmartFill); break;
                    case Cmd.ToolFillShell: UseTool(PaintTool.FillConnected); break;
                    case Cmd.ToolPick: UseTool(PaintTool.PickRegion); break;
                    case Cmd.ToolOff: SetTool(PaintTool.None); break;
                    case Cmd.ModeAdd: S.RemoveMode = false; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.ModeRemove: S.RemoveMode = true; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.ToggleMode: S.RemoveMode = !S.RemoveMode; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.Undo:
                        if (S.Regions?.CanUndo == true) { string l = S.Regions.UndoLabel; S.Regions.Undo(); SetStatus("Undid: " + l); }
                        break;
                    case Cmd.Redo:
                        if (S.Regions?.CanRedo == true) { string l = S.Regions.RedoLabel; S.Regions.Redo(); SetStatus("Redid: " + l); }
                        break;
                    case Cmd.NewRegion:
                        if (!NeedMesh()) return;
                        var r = S.NewRegion();
                        // A page's Selection Mode options cannot be re-ticked from code (SOLIDWORKS 2026): while one is
                        // open, Pick Region stays the tool, so the option shown stays the tool in use.
                        if (S.Tool == PaintTool.None || (S.Tool == PaintTool.PickRegion && !_addin.SelectionModePageOpen)) SetTool(PaintTool.SmartFill);
                        SetStatus(S.Tool == PaintTool.PickRegion ? $"'{r.Name}' added: choose a selection mode to paint it." : $"Painting '{r.Name}'.");
                        break;
                    case Cmd.FillIslands:
                        if (!NeedRegion()) return;
                        SetStatus($"Filled {S.FillIslands(S.ActiveRegion):N0} enclosed triangles.");
                        break;
                    case Cmd.GrowRing: if (NeedRegion()) S.Ring(S.ActiveRegion, true); break;
                    case Cmd.ShrinkRing: if (NeedRegion()) S.Ring(S.ActiveRegion, false); break;
                    case Cmd.ClearRegion: ClearSelection(); break;
                    case Cmd.CleanUp:
                        if (NeedRegion()) SetStatus($"Clean up changed {S.CleanUp(S.ActiveRegion):N0} triangles.");
                        break;
                    case Cmd.ToolFillet: UseTool(PaintTool.Fillet); break;
                    case Cmd.GrowToFillets:
                        if (NeedRegion()) SetStatus($"Added {S.GrowToFillets(S.ActiveRegion):N0} triangles up to the adjacent features.");
                        break;
                    case Cmd.TrimFillets:
                        if (NeedRegion()) SetStatus($"Removed {S.TrimFillets(S.ActiveRegion):N0} triangles running into fillets.");
                        break;
                    case Cmd.BoundaryToSketch:
                        if (NeedRegion()) SetStatus("Created " + _addin.RegionBoundaryToSketch(S.ActiveRegion, (double)_cornerAngle.Value));
                        break;
                    case Cmd.AnalyzeFillet:
                        if (!NeedRegion()) return;
                        var fa = S.AnalyzeFillet(S.ActiveRegion);
                        _analysisText.Text = $"{S.ActiveRegion.Name}:{Environment.NewLine}{fa.Report(1000, "mm")}";
                        _filletSketch.Enabled = fa.Stations.Count >= 2;
                        string headline = fa.IsConstant ? $"Constant fillet R {fa.MeanRadius * 1000:0.##} mm." : $"Variable fillet R {fa.MinRadius * 1000:0.##} → {fa.MaxRadius * 1000:0.##} mm.";
                        SetStatus(headline);
                        Guarded.Step("Measure Fillet: " + headline);
                        // The report used to land only in the (often hidden) Fillets tab: show it where it is seen.
                        var filletTab = _tabs.TabPages.Cast<TabPage>().FirstOrDefault(p => p.Text == "Fillets");
                        if (filletTab != null) _tabs.SelectedTab = filletTab;
                        string report = fa.Report(1000, "mm");
                        if (report.Length > 1500) report = report.Substring(0, 1500) + "\n…";
                        bool offer = fa.Stations.Count >= 2;
                        var answer = MessageBox.Show(_addin.MainWindow,
                            $"{S.ActiveRegion.Name}: {headline}\n\n{report}" +
                            (offer ? "\n\nCreate a 3D sketch with the fillet's spine and its two tangent lines?" :
                                     "\n\nToo few cross-sections for curves: select the fillet band with the Fillet Band tool first."),
                            "MeshFit – Measure Fillet", offer ? MessageBoxButtons.YesNo : MessageBoxButtons.OK, MessageBoxIcon.Information);
                        if (offer && answer == DialogResult.Yes) Execute(Cmd.FilletToSketch);
                        break;
                    case Cmd.FilletToSketch:
                        SetStatus("Created " + _addin.FilletToSketch(S.LastFilletRegion, S.LastFillet));
                        break;
                    case Cmd.AnalyzeCad:
                        ApplyFitSettings();
                        Run(() =>
                        {
                            var report = _addin.AnalyzeCad((double)_cadMaxDist.Value / 1000, Report);
                            _accuracyText.Text = report;
                            _showCad.Checked = true;
                            UpdateLegendVisibility();
                            return "Accuracy analysis done — hover over the scan to read deviations.";
                        }, title: "Accuracy analyzer");
                        break;
                    case Cmd.UnloadMesh: UnloadMesh(); break;
                    case Cmd.StepPaint:
                        if (!NeedMesh()) return;
                        S.EnsureRegion();
                        if (S.Tool == PaintTool.None || S.Tool == PaintTool.PickRegion) SetTool(PaintTool.SmartFill);
                        SetStatus($"Paint '{S.ActiveRegion.Name}' in the graphics area.");
                        break;
                    case Cmd.NextFeature: NextFeature(); break;
                    case Cmd.RegionGroups:
                        // Without a mesh, import one first and open the mode afterwards.
                        if (!S.HasMesh) { LoadMesh(() => _addin.ShowPage(_addin.RegionGroups)); break; }
                        _addin.ShowPage(_addin.RegionGroups);
                        break;
                    case Cmd.SurfacePrimitives: OpenWizard(WizardKind.Primitives); break;
                    case Cmd.ExtrusionWizard: OpenWizard(WizardKind.Extrusion); break;
                    case Cmd.RevolutionWizard: OpenWizard(WizardKind.Revolution); break;
                    case Cmd.MeshFitWizard: OpenWizard(WizardKind.MeshFit); break;
                    case Cmd.MeshSketch: if (NeedMesh()) _addin.ShowPage(_addin.MeshSketch); break;
                    case Cmd.ToolRectangle: UseTool(PaintTool.Rectangle); break;
                    case Cmd.ToolFreehand: UseTool(PaintTool.Freehand); break;
                    case Cmd.ShowRegions:
                        _addin.ShowTaskPane();
                        _tabs.SelectedIndex = 0;
                        break;
                    case Cmd.LoadMesh: LoadMesh(); break;
                    case Cmd.UseBodies: UseBodies(); break;
                    case Cmd.ExportIges: ExportIges(); break;
                    case Cmd.SaveProject: SaveProject(); break;
                    case Cmd.OpenProject: OpenProject(); break;
                    case Cmd.Settings: ShowSettings(); break;
                    case Cmd.CreateExtrude: CreateSketched(revolve: false); break;
                    case Cmd.CreateRevolve: CreateSketched(revolve: true); break;
                    case Cmd.PositionMesh: PositionMesh(); break;
                    case Cmd.ToggleZebra:
                        if (S.ZebraOn) { _addin.SetZebra(false); SetStatus("Zebra stripes off."); }
                        else { SetColorMode(ColorMode.Zebra); SetStatus("Zebra stripes on (MeshFit colours off)."); }
                        break;
                    case Cmd.ToggleCurvatureMap: _showCurvature.Checked = !_showCurvature.Checked; break;
                    case Cmd.BrushBigger: S.BrushRadius *= 1.25; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.BrushSmaller: S.BrushRadius /= 1.25; RefreshAll(); _addin.Redraw(); break;
                    case Cmd.Optimize: Optimize(); break;
                    case Cmd.ApplySuggestion:
                        if (_suggestion != null && _suggestion.Count > 0 && _suggestionRegion != null)
                        {
                            S.ApplyCandidate(_suggestionRegion, _suggestion[0]);
                            SetStatus($"Applied: {_suggestion[0].Description}. Undo reverts it.");
                            ShowSuggestion(null, null);
                            ShowResult(S.ActiveRegion);
                        }
                        break;
                    case Cmd.Fit: FitRegions(Active()); break;
                    case Cmd.FitAndGrow: FitAndGrow(); break;
                    case Cmd.CreateSurface: CreateSurfaces(Active()); break;
                    case Cmd.ReferenceGeometry: OpenWizard(WizardKind.Reference); break;
                    case Cmd.CreateReference: if (NeedRegion()) CreateReference(Active()); break;
                    case Cmd.ToggleRegionColors: _showRegions.Checked = !_showRegions.Checked; break;
                    case Cmd.HideSurfaces: SetStatus($"Hid {_addin.SetSurfacesHidden(S.Regions?.Regions ?? new List<Region>(), true)} surface(s)."); break;
                    case Cmd.ShowSurfaces: SetStatus($"Showed {_addin.SetSurfacesHidden(S.Regions?.Regions ?? new List<Region>(), false)} surface(s)."); break;
                }
            });
        }

        private void SetTool(PaintTool t)
        {
            if (t != PaintTool.None && !NeedMesh()) t = PaintTool.None;
            S.Tool = t;
            if (t != PaintTool.None)
            {
                _addin.AttachToActiveView();
                // Selecting without seeing the regions makes no sense: a selection tool turns the colours on.
                if (!S.ShowRegions) Quiet(() => { S.ShowRegions = true; _showRegions.Checked = true; });
            }
            else
            {
                _addin.CloseSelectionPanel();
                // Region colours only stayed on for selecting: with another colour mode active they go again.
                if (S.ShowCurvature || S.ShowCadDeviation || S.ZebraOn) Quiet(() => { S.ShowRegions = false; _showRegions.Checked = false; });
            }
            RefreshAll();
            _addin.Redraw();
        }

        /// <summary>A selection tool started by the user (ribbon, menus, task pane): also opens the settings panel.</summary>
        private void UseTool(PaintTool t)
        {
            SetTool(t);
            if (S.Tool != PaintTool.None) _addin.Post(_addin.ShowSelectionPanel);
        }

        // Settings the PropertyManager pages change through the task pane's controls (keeps both in step).
        internal bool StopAtFillets { set => _stopAtFillets.Checked = value; }
        internal bool ActiveOnly { set => _activeOnly.Checked = value; }
        internal bool RegionColors { set => _showRegions.Checked = value; }
        internal bool CurvatureMap { set => _showCurvature.Checked = value; }

        // ================================================================== helpers

        private void Guard(Action a)
        {
            if (_busy) { SetStatus("Busy — press Esc to cancel."); return; }
            try { a(); }
            catch (Exception ex) { Guarded.Write("Command failed: " + ex); SetStatus("Error: " + ex.Message); }
        }

        private static void Safe(Action a) => Guarded.Run("task pane", a);

        /// <summary>
        /// Every BeginInvoke callback (from worker threads, the PropertyManager, the view hook) runs inside this
        /// window's message handling: an exception escaping here would terminate SOLIDWORKS.
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            // Through Guarded.Run, which also catches access violations (corrupted-state exceptions).
            var msg = m;
            Guarded.Run("task pane message", () => base.WndProc(ref msg));
            m = msg;
        }

        /// <summary>Token of the running background job (cancelled by Esc / the Cancel button).</summary>
        private System.Threading.CancellationToken Token => _cts?.Token ?? System.Threading.CancellationToken.None;

        /// <summary>Runs work on a worker thread (pure computation only, no SOLIDWORKS calls) or inline.</summary>
        private void Run(Func<string> work, bool background = false, Action then = null, string title = null, Action failed = null)
        {
            if (title != null) Guarded.Step("Job: " + title);
            if (!background)
            {
                Cursor = Cursors.WaitCursor;
                if (title != null) BeginProgress(title);
                bool ok = false;
                try { SetStatus(work()); ok = true; }
                catch (OperationCanceledException) { SetStatus("Cancelled."); }
                catch (Exception ex) { SetStatus("Error: " + ex.Message); Guarded.Write($"Job failed: {title ?? "work"} — {ex}"); }
                finally { Cursor = Cursors.Default; if (title != null) EndProgress(); }
                if (title != null && ok) Guarded.Step("Job done: " + title);
                // The continuation runs here too: the wizard's ✔ runs its (already previewed) profile inline, and
                // skipping `then` meant the sketch and surface were never built (log of 2026-12-04).
                if (ok) then?.Invoke(); else failed?.Invoke();
                return;
            }
            _busy = true;
            S.Busy = true;
            _cts = new System.Threading.CancellationTokenSource();
            var cts = _cts;
            BeginProgress(title ?? "Working");
            UseWaitCursor = true;
            SetStatus("Working… (Esc to cancel)");
            Task.Run(work, cts.Token).ContinueWith(t => BeginInvoke((Action)(() =>
            {
                _busy = false;
                S.Busy = false;
                _cts = null;
                EndProgress();
                UseWaitCursor = false;
                bool cancelled = t.IsCanceled || cts.IsCancellationRequested ||
                                 (t.IsFaulted && t.Exception.GetBaseException() is OperationCanceledException);
                Guarded.Step($"Job {(cancelled ? "cancelled" : t.IsFaulted ? "failed" : "done")}: {title ?? "work"}" +
                             (t.IsFaulted && !cancelled ? " — " + t.Exception.GetBaseException() : ""));
                SetStatus(cancelled ? "Cancelled — nothing was changed." :
                          t.IsFaulted ? "Error: " + t.Exception.GetBaseException().Message : t.Result);
                ShowResult(S.ActiveRegion);
                S.RaiseChanged();
                if (!t.IsFaulted && !cancelled) then?.Invoke(); else failed?.Invoke();
            })));
        }

        /// <summary>Cancel button: cancel the running job; otherwise end a stroke; otherwise leave the paint tool.</summary>
        internal void CancelWork()
        {
            if (CancelRunning()) return;
            if (S.Tool != PaintTool.None) SetTool(PaintTool.None);
        }

        /// <summary>Stops whatever is running (job, curvature analysis, stroke). False if nothing was.</summary>
        private bool CancelRunning()
        {
            // The background suggestion is invisible work: stop it silently and let Esc go on to its next step.
            if (_addin.Suggestions.Running) _addin.Suggestions.Cancel();
            if (_cts != null) { _cts.Cancel(); SetStatus("Cancelling…"); return true; }
            if (_addin.CancelCurvature()) { SetStatus("Curvature analysis cancelled."); return true; }
            if (S.IsStroking) { S.EndStroke(); _addin.Redraw(); return true; }
            return false;
        }

        /// <summary>
        /// Esc, one step per press: cancel what is running → clear the selection → selection tool off → hide the
        /// colour maps (curvature, accuracy, deviation) → hide the region colours. While a MeshFit PropertyManager
        /// page is open Esc belongs to SOLIDWORKS (it cancels the page), so only running work is stopped then.
        /// </summary>
        internal void OnEscape()
        {
            // This key press was already handled when SOLIDWORKS closed the Selection Tools panel with it.
            if (DateTime.UtcNow < _escHandledUntil) return;
            if (CancelRunning() || !S.HasMesh || _addin.OtherPageOpen) return;
            _lastEscStep = DateTime.UtcNow;
            _lastEscCleared = false;
            if (S.Tool != PaintTool.None && S.ActiveRegion?.TriangleCount > 0)
            {
                _lastEscCleared = true;
                ClearSelection(" Esc again turns the selection tool off.");
                return;
            }
            if (S.Tool != PaintTool.None)
            {
                SetTool(PaintTool.None);
                SetStatus("Esc: selection tool off." + (AnyColourMap ? " Esc again hides the colour maps." : S.ShowRegions ? " Esc again hides the region colours." : ""));
                return;
            }
            if (AnyColourMap)
            {
                _showCurvature.Checked = false;   // the checkboxes update the session and redraw
                _showCad.Checked = false;
                _showDeviation.Checked = false;
                S.ShowCurvature = S.ShowCadDeviation = S.ShowDeviation = false;
                if (S.ZebraOn) { Guarded.Quiet("turning zebra stripes off", () => { _addin.SetZebra(false); }); }
                UpdateLegendWindow();
                UpdateLegendVisibility();
                S.RaiseChanged();
                SetStatus("Esc: curvature / accuracy colours hidden." + (S.ShowRegions ? " Esc again hides the region colours." : ""));
                return;
            }
            if (S.ShowRegions)
            {
                _showRegions.Checked = false;
                S.ShowRegions = false;
                S.RaiseChanged();
                SetStatus("Esc: region colours hidden. 'Region Colors' on the MeshFit tab shows them again.");
            }
        }

        private DateTime _escHandledUntil, _lastEscStep;
        private bool _lastEscCleared;

        /// <summary>
        /// SOLIDWORKS closed the Selection Tools panel because Esc was pressed. The key watcher may have handled
        /// the same press already (or will see it next): do the Esc step exactly once. When that step cleared the
        /// selection, the panel comes back and the tool stays on; otherwise the tool ends.
        /// </summary>
        internal void SelectionPanelEscaped()
        {
            var now = DateTime.UtcNow;
            bool cleared;
            if ((now - _lastEscStep).TotalSeconds < 0.6) cleared = _lastEscCleared;   // watcher was first
            else
            {
                _escHandledUntil = now.AddSeconds(0.6);                               // watcher must skip this press
                cleared = S.Tool != PaintTool.None && S.ActiveRegion?.TriangleCount > 0;
                if (cleared) ClearSelection(" Esc again turns the selection tool off.");
            }
            if (cleared) _addin.Post(_addin.ShowSelectionPanel);
            else
            {
                SetTool(PaintTool.None);
                SetStatus("Esc: selection tool off." + (AnyColourMap ? " Esc again hides the colour maps." : S.ShowRegions ? " Esc again hides the region colours." : ""));
            }
        }

        private bool AnyColourMap => S.ShowCurvature || S.ShowCadDeviation || S.ShowDeviation || S.ZebraOn;

        /// <summary>Clear Selection: the open wizard's region list, otherwise the active region's triangles (undoable).</summary>
        private void ClearSelection(string more = "")
        {
            if (S.WizardActive && S.WizardRegions.Count > 0)
            {
                S.WizardRegions.Clear();
                S.ClearSketchPreview();
                S.RaiseChanged();
                SetStatus("Selection cleared: no region in the wizard." + more);
                return;
            }
            if (!NeedRegion()) return;
            var r = S.ActiveRegion;
            int n = r.TriangleCount;
            S.ClearRegion(r);
            S.RaiseChanged();
            SetStatus($"Selection cleared: '{r.Name}' ({n:N0} triangles). Undo restores it." + more);
        }

        /// <summary>Shows the progress strip for a task.</summary>
        private void BeginProgress(string title)
        {
            _progressStage = title;
            _progressFraction = null;
            _progressClock.Restart();
            _cancel.Visible = true;
            _progressPanel.Visible = true;
            UpdateProgressDisplay();
            _progressPanel.Refresh();
        }

        private void EndProgress()
        {
            _progressClock.Stop();
            _progressPanel.Visible = false;
            _cancel.Visible = false;
            _lastBarText = null;
            try { _popup?.Hide(); } catch (Exception ex) { Guarded.Write("Progress window hide: " + ex.Message); }
            _addin.StatusBar(_status.Text);
        }

        private ProgressPopup _popup;
        private string _lastBarText;

        /// <summary>
        /// Mirrors the progress outside the task pane, which may be collapsed: the SOLIDWORKS status bar at once,
        /// and after half a second a small floating window at the bottom of the SOLIDWORKS window.
        /// </summary>
        private void ShowProgressOutside(string text)
        {
            string bar = $"{_progressStage}  —  {(_progressFraction.HasValue ? $"{_progressFraction.Value:P0}, " : "")}{(int)_progressClock.Elapsed.TotalSeconds} s  (Esc cancels)";
            if (bar != _lastBarText) { _lastBarText = bar; _addin.StatusBar("working: " + bar); }
            if (_progressClock.Elapsed.TotalSeconds < 0.5) return;
            try
            {
                if (_popup == null || _popup.IsDisposed) _popup = new ProgressPopup(() => CancelWork());
                _popup.SetProgress(text, _progressFraction);
                if (!_popup.Visible) _popup.ShowOver(_addin.MainWindow);
            }
            catch (Exception ex) { Guarded.Write("Progress window: " + ex.Message); }
        }

        /// <summary>Thread-safe progress report: current step and completed fraction (null = unknown).</summary>
        internal void Report(string stage, double? fraction)
        {
            _progressStage = stage ?? _progressStage;
            _progressFraction = fraction;
            if (InvokeRequired) { BeginInvoke((Action)UpdateProgressDisplay); return; }
            UpdateProgressDisplay();
            _progressPanel.Refresh(); // paints even while the UI thread is busy with SOLIDWORKS calls
        }

        private void UpdateProgressDisplay()
        {
            if (!_progressPanel.Visible) return;
            double secs = _progressClock.Elapsed.TotalSeconds;
            var f = _progressFraction;
            _progressLabel.Text = f.HasValue ? $"{_progressStage}  —  {f.Value:P0}, {secs:0.0} s" : $"{_progressStage}  —  {secs:0.0} s";
            if (f.HasValue)
            {
                if (_progressBar.Style != ProgressBarStyle.Continuous) _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = Math.Max(0, Math.Min(100, (int)(f.Value * 100)));
            }
            else if (_progressBar.Style != ProgressBarStyle.Marquee) _progressBar.Style = ProgressBarStyle.Marquee;
            ShowProgressOutside(_progressLabel.Text);
        }

        private bool _escWasDown;

        private void StartEscWatcher()
        {
            var timer = new Timer { Interval = 80 };
            timer.Tick += (s, e) => Safe(() =>
            {
                if (_progressPanel.Visible) UpdateProgressDisplay();
                bool down = EscKey.IsDown();
                if (down && !_escWasDown) OnEscape();
                _escWasDown = down;
            });
            timer.Start();
            Disposed += (s, e) => Safe(() => { timer.Dispose(); _popup?.Dispose(); _legendWindow?.Dispose(); });
        }

        private void SetStatus(string msg)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke((Action)(() => SetStatus(msg))); return; }
            _status.Text = msg;
            _addin.StatusBar(msg);
        }

        private bool NeedMesh()
        {
            if (S.HasMesh) return true;
            SetStatus("Load a mesh first (MeshFit tab → Load Mesh).");
            return false;
        }

        private bool NeedRegion()
        {
            if (!NeedMesh()) return false;
            if (S.ActiveRegion?.TriangleCount > 0) return true;
            SetStatus("The active region is empty — paint it first.");
            return false;
        }

        private List<Region> Active() => S.ActiveRegion == null ? new List<Region>() : new List<Region> { S.ActiveRegion };
        private List<Region> All() => S.Regions?.Regions.Where(r => r.TriangleCount > 0).ToList() ?? new List<Region>();
        private List<Region> Selected()
        {
            var sel = _regions.SelectedItems.Cast<ListViewItem>().Select(i => (Region)i.Tag).ToList();
            return sel.Count > 0 ? sel : Active();
        }

        private void ApplyFitSettings()
        {
            var o = S.FitOptions;
            o.Tolerance = (double)_tolerance.Value / 1000;
            o.Freeform.ControlPointsU = (int)_ctrlU.Value;
            o.Freeform.ControlPointsV = (int)_ctrlV.Value;
            o.Freeform.Smoothing = Math.Pow(10, (double)_smoothExp.Value);
            S.ExtentMargin = (double)_margin.Value / 100;
            o.Freeform.Margin = S.ExtentMargin;
        }
    }
}
