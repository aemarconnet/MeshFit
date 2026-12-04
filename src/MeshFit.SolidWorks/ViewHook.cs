using System;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Forms;
using MeshFit.Core.Geometry;
using SolidWorks.Interop.sldworks;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Attaches to one SOLIDWORKS model view: draws the overlay after each frame and handles painting input.
    /// While a paint tool is active, left-button and modified-wheel messages are taken directly from the
    /// view window (subclassed), so SOLIDWORKS never sees them: no selection box, no zoom on Ctrl/Shift+wheel.
    /// Middle button (rotate/pan) and plain wheel (zoom) still reach SOLIDWORKS. The right button opens the MeshFit
    /// paint menu instead of the SOLIDWORKS one, which only knows about SOLIDWORKS selections.
    /// If the window cannot be subclassed, the SOLIDWORKS mouse notifications are used as a fallback.
    /// </summary>
    internal sealed class ViewHook : IDisposable
    {
        private const int MK_LBUTTON = 0x0001, MK_SHIFT = 0x0004, MK_CONTROL = 0x0008;
        private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202,
                          WM_LBUTTONDBLCLK = 0x0203, WM_MOUSEWHEEL = 0x020A, WM_CAPTURECHANGED = 0x0215,
                          WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B,
                          WM_KEYDOWN = 0x0100, VK_DELETE = 0x2E;

        private readonly ModelView _view;
        private readonly IModelDoc2 _doc;
        private readonly Mouse _mouse;
        private readonly IMathUtility _math;
        private readonly Session _session;
        private readonly OverlayRenderer _renderer;
        private readonly InputWindow _input;
        private readonly PartDoc _part;
        private ScreenProjector _projector;
        private readonly Stopwatch _redrawClock = Stopwatch.StartNew();
        private bool _disposed;

        public event Action Destroyed;
        /// <summary>Brush radius changed by the wheel (UI should refresh).</summary>
        public event Action BrushResized;
        /// <summary>Right click while painting: show the MeshFit menu at this screen point.</summary>
        public event Action<System.Drawing.Point> ContextMenuRequested;
        /// <summary>Delete pressed in the view while painting.</summary>
        public event Action DeletePressed;
        public ModelView View => _view;

        public ViewHook(ModelView view, IModelDoc2 doc, IMathUtility math, Session session, OverlayRenderer renderer)
        {
            _view = view; _doc = doc; _math = math; _session = session; _renderer = renderer;
            _view.BufferSwapNotify += OnBufferSwap;
            _view.DestroyNotify2 += OnDestroy;
            _view.ViewChangeNotify += OnViewChange;
            _part = doc as PartDoc;
            try { if (_part != null) _part.DeleteSelectionPreNotify += OnDeleteSelectionPre; }
            catch (Exception ex) { Guarded.Write("Delete guard not available: " + ex.Message); }
            _session.HoverChanged += ThrottledRedraw;

            try
            {
                var hwnd = new IntPtr(_view.GetViewHWndx64());
                if (hwnd != IntPtr.Zero) _input = new InputWindow(this, hwnd);
            }
            catch (Exception ex) { Trace.WriteLine("MeshFit: view subclass failed, using mouse notifications: " + ex.Message); }

            _mouse = _view.GetMouse();
            _mouse.MouseLBtnDownNotify += (x, y, w) => _input == null ? Safe("mouse down", () => Down(x, y, w)) : 0;
            _mouse.MouseLBtnUpNotify += (x, y, w) => _input == null ? Safe("mouse up", Up) : 0;
            _mouse.MouseMoveNotify += (x, y, w) => _input == null ? Safe("mouse move", () => Move(x, y, w)) : 0;
        }

        private ScreenProjector Projector => _projector ?? (_projector = new ScreenProjector(_view, _math));

        private int OnViewChange(object view)
        {
            _projector = null;
            return 0;
        }

        private static int Safe(string what, Func<int> a)
        {
            try { return a(); }
            catch (Exception ex) { Guarded.Report(what, ex); return 0; }
        }

        /// <summary>
        /// Draws the overlay after SOLIDWORKS has drawn the frame. A fault inside the graphics driver (access
        /// violation) would otherwise end SOLIDWORKS: it is caught here, logged, and the overlay is switched off.
        /// </summary>
        [HandleProcessCorruptedStateExceptions, SecurityCritical]
        private int OnBufferSwap()
        {
            if (_renderer.Failed) return 0;
            try
            {
                // Refresh the pick projection every frame: any rotate/zoom/pan ends with a redraw.
                _projector = new ScreenProjector(_view, _math);
                _renderer.Draw(_projector.PixelSize);
            }
            catch (AccessViolationException ex)
            {
                _renderer.Failed = true;
                Guarded.Write("Graphics driver fault while drawing the overlay; overlay switched off: " + ex);
                _session.Say("The graphics driver failed drawing the MeshFit overlay, so the overlay is off. Details in the MeshFit log.");
            }
            catch (Exception ex) { Guarded.Write("Overlay draw: " + ex.Message); }
            return 0;
        }

        private bool PaintActive => _session.Tool != PaintTool.None && _session.HasMesh && !_session.Busy;

        // ------------------------------------------------------------------ input handlers

        // Rectangle / Freehand selection being dragged (screen pixels).
        private List<(double x, double y)> _shape;
        private bool _shapeRemove;

        private int Down(int x, int y, int wParam)
        {
            if (!PaintActive) return 0;
            if (_session.IsShapeTool)
            {
                _shape = new List<(double x, double y)> { (x, y) };
                _shapeRemove = _session.RemoveMode ^ ((wParam & MK_SHIFT) != 0);
                UpdateShapeOutline(x, y);
                Redraw();
                return 0;
            }
            try
            {
                bool shift = (wParam & MK_SHIFT) != 0, ctrl = (wParam & MK_CONTROL) != 0;
                Projector.PickLine(x, y, out var p, out var d);
                // Remember the anchor before the stroke starts (Ctrl+click paints from it).
                var anchor = _session.LastPaintPoint;
                double anchorRadius = _session.LastPaintRadius;
                if (!_session.BeginStroke(p, d, shift)) { Redraw(); return 0; }
                if (ctrl && anchor.HasValue && _session.Tool != PaintTool.PickRegion)
                    PaintLine(anchor.Value, anchorRadius, x, y, _session.BrushRadius);
                else
                    _session.StrokeSample(p, d, _session.BrushRadius);
                Redraw();
            }
            catch (Exception ex) { _session.Say("Paint failed: " + ex.Message); }
            return 0;
        }

        /// <summary>
        /// Straight line in screen space (current view) from the anchor point to the pixel, sampled so the
        /// brush overlaps, with the radius blended from the anchor's to the current one.
        /// </summary>
        private void PaintLine(Vec3 anchor, double r0, int x1, int y1, double r1)
        {
            var proj = Projector;
            proj.ToPixel(anchor, out double x0, out double y0);
            double px = proj.PixelSize;
            double lenPx = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
            double stepPx = Math.Max(1, 0.4 * Math.Min(r0, r1) / px);
            int n = (int)Math.Min(2000, Math.Ceiling(lenPx / stepPx));
            for (int i = 0; i <= n; i++)
            {
                double f = n == 0 ? 1 : (double)i / n;
                proj.PickLine(x0 + (x1 - x0) * f, y0 + (y1 - y0) * f, out var p, out var d);
                _session.StrokeSample(p, d, r0 + (r1 - r0) * f);
            }
        }

        private int Up()
        {
            if (_shape != null)
            {
                var poly = _session.Tool == PaintTool.Rectangle ? Rectangle(_shape) : _shape;
                _shape = null;
                _session.ShapeOutline.Clear();
                try
                {
                    int n = _session.SelectInScreenPolygon(Projector, poly, _shapeRemove);
                    _session.Say(n == 0 ? "Nothing visible inside the outline." : $"{(_shapeRemove ? "Removed" : "Selected")} {n:N0} triangles.");
                }
                catch (Exception ex) { _session.Say("Selection failed: " + ex.Message); }
                Redraw();
                return 0;
            }
            if (!_session.IsStroking) return 0;
            _session.EndStroke();
            Redraw();
            return 0;
        }

        private int Move(int x, int y, int wParam)
        {
            if (!_session.HasMesh || _session.Busy) return 0;
            // Without a tool, only track the cursor when the deviation readout needs it.
            if (_session.Tool == PaintTool.None && !_session.ShowDeviation && !_session.ShowCadDeviation) return 0;
            try
            {
                if (_shape != null)
                {
                    if ((wParam & MK_LBUTTON) == 0) { Up(); return 0; }
                    UpdateShapeOutline(x, y);
                    ThrottledRedraw();
                    return 0;
                }
                if ((wParam & MK_LBUTTON) == 0 && _session.IsStroking) _session.EndStroke();
                _session.LinePreview = (wParam & MK_CONTROL) != 0 && _session.LastPaintPoint.HasValue && !_session.IsStroking;
                Projector.PickLine(x, y, out var p, out var d);
                _session.Hover(p, d);
                if (_session.IsStroking)
                {
                    _session.StrokeSample(p, d, _session.BrushRadius);
                    ThrottledRedraw();
                }
            }
            catch (Exception ex) { Trace.WriteLine("MeshFit move: " + ex); }
            return 0;
        }

        private static List<(double x, double y)> Rectangle(List<(double x, double y)> s)
        {
            var a = s[0]; var b = s[s.Count - 1];
            return new List<(double x, double y)> { (a.x, a.y), (b.x, a.y), (b.x, b.y), (a.x, b.y) };
        }

        /// <summary>Adds the cursor to the shape and rebuilds its outline as model points in front of the mesh.</summary>
        private void UpdateShapeOutline(int x, int y)
        {
            if (_session.Tool == PaintTool.Rectangle)
            {
                if (_shape.Count < 2) _shape.Add((x, y)); else _shape[1] = (x, y);
            }
            else
            {
                var last = _shape[_shape.Count - 1];
                if ((last.x - x) * (last.x - x) + (last.y - y) * (last.y - y) >= 9) _shape.Add((x, y));
            }
            var outline = _session.Tool == PaintTool.Rectangle ? Rectangle(_shape) : _shape;
            var b = _session.Mesh.Bounds;
            var centre = b.Center;
            double radius = 0.5 * b.Diagonal;
            _session.ShapeOutline.Clear();
            foreach (var (px, py) in outline)
            {
                Projector.PickLine(px, py, out var p, out var d);
                _session.ShapeOutline.Add(p + d * ((centre - p).Dot(d) + radius));
            }
        }

        /// <summary>Ctrl/Shift + wheel: resize the brush by 10% per notch (Photoshop style).</summary>
        private void Wheel(int delta)
        {
            double f = Math.Pow(1.1, delta / 120.0);
            _session.BrushRadius = Math.Max(1e-5, Math.Min(10, _session.BrushRadius * f));
            BrushResized?.Invoke();
            Redraw();
        }

        private void ThrottledRedraw()
        {
            if (_redrawClock.ElapsedMilliseconds < 30) return;
            Redraw();
        }

        public void Redraw()
        {
            _redrawClock.Restart();
            try { _view.GraphicsRedraw(null); } catch { /* view closing */ }
        }

        /// <summary>
        /// Deleting features while a MeshFit wizard page is open crashed SOLIDWORKS (twice, in its own .NET code).
        /// Returning 1 (S_FALSE) cancels the delete; MeshFit's own deletes pass.
        /// </summary>
        private int OnDeleteSelectionPre()
        {
            try
            {
                if (!_session.WizardActive || _session.InternalDelete) return 0;
                Guarded.Step("Delete blocked while a wizard is open");
                _session.Say("Close the wizard (✔ or ✖) before deleting features.");
                return 1;
            }
            catch (Exception ex) { Guarded.Report("delete pre-notify", ex); return 0; }
        }

        private int OnDestroy(int destroyType)
        {
            Dispose();
            Destroyed?.Invoke();
            return 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _session.HoverChanged -= ThrottledRedraw;
            Guarded.Quiet("releasing the view window hook", () => { _input?.ReleaseHandle(); });
            try
            {
                _view.BufferSwapNotify -= OnBufferSwap;
                _view.DestroyNotify2 -= OnDestroy;
                _view.ViewChangeNotify -= OnViewChange;
                if (_part != null) _part.DeleteSelectionPreNotify -= OnDeleteSelectionPre;
            }
            catch { /* SOLIDWORKS already released the view */ }
        }

        // ------------------------------------------------------------------ window subclass

        /// <summary>Subclasses the view window to take left-button and modified-wheel input while painting.</summary>
        private sealed class InputWindow : NativeWindow
        {
            private readonly ViewHook _h;
            private bool _captured;

            public InputWindow(ViewHook h, IntPtr hwnd)
            {
                _h = h;
                AssignHandle(hwnd);
            }

            private static int X(IntPtr lp) => (short)((long)lp & 0xFFFF);
            private static int Y(IntPtr lp) => (short)(((long)lp >> 16) & 0xFFFF);

            protected override void WndProc(ref Message m)
            {
                try
                {
                    bool paint = _h.PaintActive;
                    switch (m.Msg)
                    {
                        case WM_LBUTTONDOWN:
                        case WM_LBUTTONDBLCLK:
                            if (!paint) break;
                            Capture(true);
                            _h.Down(X(m.LParam), Y(m.LParam), (int)(long)m.WParam);
                            return; // swallow: no SOLIDWORKS selection or selection box
                        case WM_LBUTTONUP:
                            if (!paint && !_captured) break;
                            _h.Up();
                            Capture(false);
                            if (paint) return;
                            break;
                        case WM_MOUSEMOVE:
                            _h.Move(X(m.LParam), Y(m.LParam), (int)(long)m.WParam);
                            if (paint && ((int)(long)m.WParam & MK_LBUTTON) != 0) return;
                            break;
                        case WM_MOUSEWHEEL:
                        {
                            int keys = (int)((long)m.WParam & 0xFFFF);
                            int delta = (short)(((long)m.WParam >> 16) & 0xFFFF);
                            if (paint && (keys & (MK_CONTROL | MK_SHIFT)) != 0) { _h.Wheel(delta); return; }
                            break;
                        }
                        case WM_RBUTTONDOWN:
                            if (paint) return;
                            break;
                        case WM_RBUTTONUP:
                            if (!paint) break;
                            _h.ContextMenuRequested?.Invoke(Cursor.Position);
                            return;
                        case WM_CONTEXTMENU:
                            if (paint) return;
                            break;
                        case WM_KEYDOWN:
                            if (paint && (long)m.WParam == VK_DELETE) { _h.DeletePressed?.Invoke(); return; }
                            break;
                        case WM_CAPTURECHANGED:
                            if (_captured && m.LParam != Handle) { _captured = false; _h.Up(); }
                            break;
                    }
                }
                catch (Exception ex) { Guarded.Report("view input", ex); }

                // This NativeWindow is the outermost managed frame around the SOLIDWORKS view's own window
                // procedure. While SOLIDWORKS handles a click (selection, PropertyManager routing, nested message
                // loops) it can run .NET code that throws; without this catch the exception unwinds out of our
                // subclass and terminates SOLIDWORKS (crash reports: USER32 → clr → System.Windows.Forms → mfc →
                // sldworks → … → RaiseException, with nothing in MeshFit.log). Contain it and log the details.
                try { base.WndProc(ref m); }
                catch (Exception ex)
                {
                    Guarded.Report($"SOLIDWORKS view message 0x{m.Msg:X4}", ex);
                    Guarded.Quiet("status message", () => { _h._session.Say("SOLIDWORKS raised an error handling that click (logged). Save your work."); });
                }
            }

            private void Capture(bool on)
            {
                if (on) { _captured = true; SetCapture(Handle); }
                else if (_captured) { _captured = false; ReleaseCapture(); }
            }

            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hWnd);
            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ReleaseCapture();
        }
    }
}
