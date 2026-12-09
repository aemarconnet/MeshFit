using System;
using System.Collections.Generic;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;

namespace MeshFit.SolidWorks
{
    /// <summary>Glue between the PropertyManager pages (Region Groups, modeling wizards, Mesh Sketch) and the add-in.</summary>
    public sealed partial class SwAddin
    {
        private readonly Dictionary<string, PageBase> _pages = new Dictionary<string, PageBase>();
        private bool _pageRefreshQueued;

        internal RegionGroupsPage RegionGroups => GetPage("regions", () => new RegionGroupsPage(this));
        internal WizardPage Wizard(WizardKind kind) => GetPage("wizard" + kind, () => new WizardPage(this, kind));
        internal MeshSketchPage MeshSketch => GetPage("sketch", () => new MeshSketchPage(this));
        internal SelectionPage SelectionTools => GetPage("selection", () => new SelectionPage(this));

        /// <summary>True while a MeshFit page other than Selection Tools is open (Esc then belongs to that page).</summary>
        internal bool OtherPageOpen
        {
            get
            {
                foreach (var kv in _pages) if (kv.Key != "selection" && kv.Value.IsOpen) return true;
                return false;
            }
        }

        internal bool SelectionPanelOpen => _pages.TryGetValue("selection", out var p) && p.IsOpen;

        /// <summary>True while a page with Selection Mode options (Region Groups, Selection Tools) is open.</summary>
        internal bool SelectionModePageOpen => SelectionPanelOpen || (_pages.TryGetValue("regions", out var p) && p.IsOpen);

        /// <summary>Opens the Selection Tools panel for a selection tool started outside the other MeshFit pages.</summary>
        internal void ShowSelectionPanel()
        {
            if (Session.Tool == PaintTool.None || AnyPageOpen) return;
            ShowPage(SelectionTools);
        }

        internal void CloseSelectionPanel()
        {
            if (_pages.TryGetValue("selection", out var p) && p.IsOpen) p.CloseFromCode();
        }

        private T GetPage<T>(string key, Func<T> create) where T : PageBase
        {
            if (!_pages.TryGetValue(key, out var p))
            {
                p = create();
                _pages[key] = p;
                if (_pages.Count == 1) Session.Changed += QueuePageRefresh;
            }
            return (T)p;
        }

        /// <summary>Opens a PropertyManager page; a failure is reported instead of looking like a dead button.</summary>
        internal void ShowPage(PageBase page)
        {
            // SOLIDWORKS shows one PropertyManager page at a time and silently ignores a new one while another is up
            // (the Extrusion Wizard never appeared while the Selection Tools panel was open). Close ours first and
            // open the new page once SOLIDWORKS has finished closing the old one.
            var others = new List<PageBase>();
            foreach (var p in _pages.Values) if (p != page && p.IsOpen) others.Add(p);
            if (others.Count > 0)
            {
                foreach (var p in others)
                {
                    Guarded.Write($"Closing {p.Title} for {page.Title}");
                    p.CloseFromCode();
                }
                Post(() =>
                {
                    foreach (var p in others) if (p.IsOpen) Guarded.Write($"{p.Title} still open while opening {page.Title}");
                    ShowPageNow(page);
                });
                return;
            }
            ShowPageNow(page);
        }

        private void ShowPageNow(PageBase page)
        {
            try
            {
                Guarded.Write("Opening " + page.Title);
                page.Show();
            }
            catch (Exception ex)
            {
                Guarded.Write(page.Title + " failed: " + ex);
                MessageBox.Show(MainWindow, $"The {page.Title} page could not be opened:\n{ex.Message}", "MeshFit",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private System.Windows.Forms.Timer _pageTimer;
        private DateTime _lastPageRefresh = DateTime.MinValue, _pageRefreshAsked;

        /// <summary>
        /// Session.Changed fires for every brush dab: coalesce page refreshes onto the UI thread, at most one every
        /// quarter second and none while the mouse is painting (SOLIDWORKS 2026 faulted in page writes made during
        /// strokes and right after big changes). The page catches up once the stroke ends.
        /// </summary>
        private void QueuePageRefresh()
        {
            if (_pageRefreshQueued) return;
            if (!AnyPageOpen) return;
            _pageRefreshQueued = true;
            _pageRefreshAsked = DateTime.UtcNow;
            Post(StartPageTimer);   // Changed can fire off the UI thread; the timer must be made on it
        }

        private void StartPageTimer()
        {
            if (_pageTimer == null)
            {
                _pageTimer = new System.Windows.Forms.Timer { Interval = 100 };
                _pageTimer.Tick += (s, e) => Guarded.Run("page refresh", PageTimerTick);
            }
            _pageTimer.Start();
        }

        private void PageTimerTick()
        {
            var now = DateTime.UtcNow;
            bool waitedLong = (now - _pageRefreshAsked).TotalSeconds > 3;
            if (!waitedLong && (Session.IsStroking || (now - _lastPageRefresh).TotalMilliseconds < 250)) return;
            _pageTimer.Stop();
            _pageRefreshQueued = false;
            _lastPageRefresh = now;
            foreach (var p in new List<PageBase>(_pages.Values)) if (p.IsOpen) p.Refresh();
        }

        /// <summary>Runs an action later on the SOLIDWORKS UI thread (after the current callback returns).</summary>
        internal void Post(Action a)
        {
            Action safe = () => Guarded.Run("posted action", a);
            if (_control != null && _control.IsHandleCreated) _control.BeginInvoke(safe);
            else safe();
        }

        internal void Do(Cmd c) => _control?.Execute(c);

        /// <summary>True while any MeshFit PropertyManager page is open.</summary>
        internal bool AnyPageOpen
        {
            get
            {
                foreach (var p in _pages.Values) if (p.IsOpen) return true;
                return false;
            }
        }

        internal TaskPaneControl Control => _control;

        /// <summary>The SOLIDWORKS main window: owner for MeshFit windows so they stay in front of it.</summary>
        internal IWin32Window MainWindow
        {
            get
            {
                try
                {
                    long h = ((IFrame)_app.Frame()).GetHWndx64();
                    if (h != 0) return new Win32Window(new IntPtr(h));
                }
                catch { /* fall back to the task pane */ }
                return _control;
            }
        }

        private sealed class Win32Window : IWin32Window
        {
            public Win32Window(IntPtr h) { Handle = h; }
            public IntPtr Handle { get; }
        }

        /// <summary>Mirrors MeshFit messages in the SOLIDWORKS status bar (visible even when the task pane is closed).</summary>
        internal void StatusBar(string msg)
        {
            Guarded.Quiet("status bar text", () => { ((IFrame)_app?.Frame())?.SetStatusBarText("MeshFit: " + msg); });
        }

        /// <summary>Opens the MeshFit task pane.</summary>
        internal void ShowTaskPane()
        {
            Guarded.Quiet("showing the task pane", () => { _pane?.ShowView(); });
        }

        internal void SetToolFromPage(PaintTool t) => _control?.SetToolExternal(t);

        internal void DeleteActiveRegion() => _control?.DeleteActiveRegion();

        /// <summary>Sets the fit tolerance (metres).</summary>
        internal void SetTolerance(double metres) => _control?.SetTolerance(metres);
    }
}
