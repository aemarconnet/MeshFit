using System;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Plumbing shared by the MeshFit PropertyManager pages (Region Groups, the modeling wizards, Mesh Sketch):
    /// creation, refresh, control helpers and the handler interface. Every SOLIDWORKS callback is guarded, and
    /// change notifications are ignored while the page is being built or refreshed from the session.
    /// </summary>
    [ComVisible(true)]
    public abstract class PageBase : IPropertyManagerPage2Handler9
    {
        internal readonly SwAddin Addin;
        internal Session S => Addin.Session;
        protected PropertyManagerPage2 Page;
        protected bool Updating, Building;
        private bool _open;
        private int _closeReason;
        private readonly string _title;

        internal PageBase(SwAddin addin, string title)
        {
            Addin = addin;
            _title = title;
        }

        public bool IsOpen => _open;

        /// <summary>True when the page was closed with its ✖ button (not by Esc or by another page opening).</summary>
        protected bool CancelledByUser => !_codeClose && _closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Cancel;
        internal string Title => _title;

        /// <summary>True when the page was closed with Esc.</summary>
        protected bool ClosedByEscape => !_codeClose && _closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_UserEscape;

        /// <summary>True when the page was closed by ✔, ✖ or Esc (not because another page or command took over).</summary>
        protected bool ClosedByUser => !_codeClose && (_closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Okay ||
                                       _closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Cancel || ClosedByEscape);

        // MeshFit closed the page itself (another MeshFit page is opening, or the page is rebuilt): SOLIDWORKS reports
        // that as ✔, but nothing may be created and nothing undone.
        private bool _codeClose;

        /// <summary>
        /// Closes the page from MeshFit (never from inside one of its own SOLIDWORKS callbacks). It counts as neither
        /// ✔ nor ✖: no feature is created and nothing is undone.
        /// </summary>
        internal void CloseFromCode()
        {
            if (!_open || Page == null) return;
            var p = Page;
            _codeClose = true;
            Guarded.Run(_title + " close", () => p.Close(true));   // SOLIDWORKS calls OnClose and AfterClose inside
        }

        /// <summary>True while the page is being rebuilt after SOLIDWORKS faulted in one of its controls.</summary>
        protected bool Reopening { get; private set; }
        private int _reopens;
        private const int MaxReopens = 3;

        /// <summary>Pages that can be rebuilt without losing the user's work (Region Groups, Selection Tools).</summary>
        protected virtual bool CanReopen => false;

        /// <summary>Rebuilds the page with fresh controls (SOLIDWORKS faulted in one of the old ones).</summary>
        private void Reopen()
        {
            if (!_open || Page == null) return;
            _reopens++;
            Guarded.Step($"{_title}: rebuilding the page after the SOLIDWORKS fault ({_reopens} of {MaxReopens})");
            Reopening = true;
            try { CloseFromCode(); }
            finally { Reopening = false; }
            Addin.Post(() =>
            {
                if (_open) return;
                Reopening = true;
                try { Show(); }
                finally { Reopening = false; }
            });
        }

        /// <summary>OK, Cancel, Undo/Redo, locked page and pushpin (= Design X's "Lock": OK keeps the command open).</summary>
        protected virtual int Options => (int)(swPropertyManagerPageOptions_e.swPropertyManagerOptions_OkayButton |
                                               swPropertyManagerPageOptions_e.swPropertyManagerOptions_CancelButton |
                                               swPropertyManagerPageOptions_e.swPropertyManagerOptions_UndoButton |
                                               swPropertyManagerPageOptions_e.swPropertyManagerOptions_RedoButton |
                                               swPropertyManagerPageOptions_e.swPropertyManagerOptions_LockedPage |
                                               swPropertyManagerPageOptions_e.swPropertyManagerOptions_PushpinButton);

        internal void Show()
        {
            if (_open)
            {
                // SOLIDWORKS ignores Show2 while another PropertyManager page is up: the page then never appeared and
                // never closes, and every later click on its button did nothing. Such a page is dropped and rebuilt.
                if (_activated || (DateTime.UtcNow - _shownAt).TotalSeconds < 2) return;
                Guarded.Step(_title + ": never appeared in SOLIDWORKS, building it again");
                _open = false;
                Page = null;
            }
            _activated = false;
            _codeClose = false;
            int err = 0;
            Page = Addin.App.CreatePropertyManagerPage(_title, Options, this, ref err) as PropertyManagerPage2;
            if (Page == null)
                throw new InvalidOperationException($"SOLIDWORKS could not create the {_title} page (error {err}). Open a part document and try again.");
            // SOLIDWORKS fires change notifications while controls are created and ranged: ignore them.
            Building = true;
            try
            {
                _message = null;
                _written.Clear();
                _controls.Clear();
                _controlsFailed = false;
                Guarded.Step(_title + ": building controls");
                Build();
                _open = true;
                Opened();
                Refresh();
                _shownAt = DateTime.UtcNow;   // before Show2: SOLIDWORKS may activate the page inside it
                Page.Show2(0);
                Guarded.Step(_title + ": open");
            }
            catch
            {
                _open = false;
                Page = null;
                throw;
            }
            finally { Building = false; }
        }

        /// <summary>Copies the session state into the controls (safe to call any time).</summary>
        [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions, System.Security.SecurityCritical]
        internal void Refresh()
        {
            if (!_open || Page == null || _controlsFailed) return;
            // SOLIDWORKS 2026 faulted (access violation in ListBox.Clear, Label.Caption, Checkbox.Checked) on the first
            // control write after the page appeared: always about 1.5 s after Show2 in the logs of 2026-12-03/04, and
            // after such a fault the page no longer reported the user's edits. Pages written later than that worked.
            // Changes are therefore held back until SOLIDWORKS has activated the page and it has been up a while.
            if (!Building && !Settled)
            {
                DeferRefresh();
                return;
            }
            Updating = true;
            try { RefreshControls(); }
            catch (AccessViolationException ex)
            {
                // SOLIDWORKS faulted inside a control call: stop touching this page's controls until it reopens.
                _controlsFailed = true;
                bool rebuild = CanReopen && _reopens < MaxReopens;
                Guarded.Write($"{_title}: SOLIDWORKS faulted updating the page" + (rebuild ? ", rebuilding it" : " (page controls switched off)") + $": {ex}");
                if (rebuild) Addin.Post(() => Guarded.Run(_title + " rebuild", Reopen));
                else Guarded.Quiet("status message", () => { S.Say($"{_title}: SOLIDWORKS failed updating the page; close and reopen it. Details in the MeshFit log."); });
            }
            catch (Exception ex) { Guarded.Write($"{_title} refresh: {ex.Message}"); }
            finally { Updating = false; }
        }

        private bool _controlsFailed;
        private DateTime _shownAt = DateTime.MinValue;
        private DateTime _activatedAt = DateTime.MinValue;
        private const double SettleAfterActivation = 2.5, SettleWithoutActivation = 5;
        private System.Windows.Forms.Timer _settleTimer;

        /// <summary>The page has been on screen long enough for SOLIDWORKS 2026 to accept control writes.</summary>
        private bool Settled
        {
            get
            {
                var now = DateTime.UtcNow;
                return _activated ? (now - _activatedAt).TotalSeconds >= SettleAfterActivation
                                  : (now - _shownAt).TotalSeconds >= SettleWithoutActivation;
            }
        }

        /// <summary>One refresh once the page has settled (UI-thread timer; never re-entered from SOLIDWORKS).</summary>
        private void DeferRefresh()
        {
            if (_settleTimer != null) return;
            _settleTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _settleTimer.Tick += (s, e) => Guarded.Run(_title + " settled refresh", () =>
            {
                if (_open && !Settled) return;
                Guarded.Quiet("stopping the refresh timer", () => { _settleTimer?.Stop(); _settleTimer?.Dispose(); });
                _settleTimer = null;
                if (_open) { Guarded.Step(_title + ": first update after opening"); Refresh(); }
            });
            _settleTimer.Start();
        }

        protected abstract void Build();
        protected abstract void RefreshControls();
        protected virtual void Opened() { }
        /// <summary>The page has gone; <paramref name="ok"/> is true for ✔ (or Apply).</summary>
        protected virtual void Closed(bool ok) { }

        /// <summary>
        /// ✔ pressed: capture what the command needs now and return the work to run once SOLIDWORKS is idle
        /// (after the page has closed, or stayed open when pinned). Null = nothing to do.
        /// </summary>
        protected virtual Action Accept() => null;

        /// <summary>After the accepted work ran while the pushpin (Lock) kept the command open.</summary>
        protected virtual void AcceptedWhilePinned() => Refresh();

        protected virtual void ButtonPressed(int id) { }
        protected virtual void CheckChanged(int id, bool check) { }
        protected virtual void OptionChecked(int id) { }
        protected virtual void NumberChanged(int id, double value) { }
        protected virtual void TextChanged(int id, string text) { }
        protected virtual void ListChanged(int id, int item) { }
        protected virtual void ComboChanged(int id, int item) { }
        protected virtual void SelectionChanged(int id, int count) { }
        protected virtual bool AcceptSelection(int id, object selection, int selType) => true;
        protected virtual void UndoPressed() => Addin.Do(Cmd.Undo);
        protected virtual void RedoPressed() => Addin.Do(Cmd.Redo);

        // ------------------------------------------------------------------ control helpers

        protected PropertyManagerPageGroup Group(int id, string caption, bool expanded = true)
        {
            int opts = (int)swAddGroupBoxOptions_e.swGroupBoxOptions_Visible;
            if (expanded) opts |= (int)swAddGroupBoxOptions_e.swGroupBoxOptions_Expanded;
            return (PropertyManagerPageGroup)Page.AddGroupBox(id, caption, opts);
        }

        protected T Add<T>(PropertyManagerPageGroup g, int id, swPropertyManagerPageControlType_e type, string caption, string tip) where T : class
        {
            int ctl = (int)(swAddControlOptions_e.swControlOptions_Visible | swAddControlOptions_e.swControlOptions_Enabled);
            short left = (short)swPropertyManagerPageControlLeftAlign_e.swControlAlign_LeftEdge;
            var c = g.AddControl2(id, (short)type, caption, left, ctl, tip) as T;
            if (c != null) _controls[id] = c;
            return c;
        }

        protected PropertyManagerPageButton Button(PropertyManagerPageGroup g, int id, string caption, string tip) =>
            Add<PropertyManagerPageButton>(g, id, swPropertyManagerPageControlType_e.swControlType_Button, caption, tip);

        protected PropertyManagerPageCheckbox Check(PropertyManagerPageGroup g, int id, string caption, string tip) =>
            Add<PropertyManagerPageCheckbox>(g, id, swPropertyManagerPageControlType_e.swControlType_Checkbox, caption, tip);

        protected PropertyManagerPageOption Option(PropertyManagerPageGroup g, int id, string caption, string tip) =>
            Add<PropertyManagerPageOption>(g, id, swPropertyManagerPageControlType_e.swControlType_Option, caption, tip);

        protected PropertyManagerPageLabel Label(PropertyManagerPageGroup g, int id, string caption, string tip = "") =>
            Add<PropertyManagerPageLabel>(g, id, swPropertyManagerPageControlType_e.swControlType_Label, caption, tip);

        /// <summary>A caption label followed by a number box with SOLIDWORKS units (length or angle).</summary>
        protected PropertyManagerPageNumberbox Number(PropertyManagerPageGroup g, int labelId, int id, string caption, string tip,
                                                            swNumberboxUnitType_e unit, double min, double max, double inc)
        {
            Label(g, labelId, caption);
            var n = Add<PropertyManagerPageNumberbox>(g, id, swPropertyManagerPageControlType_e.swControlType_Numberbox, "", tip);
            try { n?.SetRange2((int)unit, min, max, true, inc, inc * 10, inc / 10); } catch { /* cosmetic */ }
            return n;
        }

        protected PropertyManagerPageListbox List(PropertyManagerPageGroup g, int id, string tip, short height)
        {
            var l = Add<PropertyManagerPageListbox>(g, id, swPropertyManagerPageControlType_e.swControlType_Listbox, "", tip);
            try { if (l != null) l.Height = height; } catch { /* cosmetic */ }
            return l;
        }

        /// <summary>Replaces a list's items only when they changed (avoids flicker while painting).</summary>
        protected void SetItems(PropertyManagerPageListbox list, string[] items, ref string[] shown)
        {
            if (list == null || !CanWrite) return;
            if (shown != null && shown.Length == items.Length && System.Linq.Enumerable.SequenceEqual(shown, items)) return;
            if (shown != null) list.Clear();   // a fresh list is empty already
            if (items.Length > 0) list.AddItems(items);
            shown = items;
            Forget(list);   // the list's selection was reset with its items
        }

        // Controls are written only when their value changes: fewer SOLIDWORKS calls, and no echo notifications.
        // NEVER read a control's value back from SOLIDWORKS (Caption, Checked, Value, Text, CurrentSelection):
        // in SOLIDWORKS 2026 (WPF PropertyManager) IPropertyManagerPageLabel.Caption's getter raised an access
        // violation during a page refresh and killed SOLIDWORKS (dump of 2026-12-02). What was last written is
        // remembered here instead; the user's own edits arrive through the change handlers and are written back
        // from the session on the next refresh.
        private readonly System.Collections.Generic.Dictionary<object, object> _written =
            new System.Collections.Generic.Dictionary<object, object>();

        private bool Changed(object control, object value)
        {
            if (control == null) return false;
            if (_written.TryGetValue(control, out var last) && Equals(last, value)) return false;
            _written[control] = value;
            return true;
        }

        // Controls by id, so a change notification can record what the control now shows.
        private readonly System.Collections.Generic.Dictionary<int, object> _controls =
            new System.Collections.Generic.Dictionary<int, object>();

        /// <summary>
        /// The user edited control <paramref name="id"/>: remember what it shows now. The next refresh writes it only
        /// if the session ended up with a different value and leaves every other control alone. (Rewriting the whole
        /// page after every edit multiplied the SOLIDWORKS calls, and SOLIDWORKS 2026 faulted in those writes.)
        /// </summary>
        private void Remember(int id, object shown)
        {
            if (_controls.TryGetValue(id, out var c)) _written[c] = shown;
        }

        /// <summary>A control the user edited directly: its last written value no longer matches what it shows.</summary>
        protected void Forget(object control) { if (control != null) _written.Remove(control); }

        // Controls are written ONLY while the page is being built (before Show2). SOLIDWORKS 2026 faulted on control
        // writes at any time after the page was up (ListBox.Clear, Label.Caption, Checkbox.Checked; logs of 2026-12-03
        // and 04, early and late), and a page that had faulted, even rebuilt, stopped reporting the user's edits.
        // Live information goes into the page message instead (SetMessage3 never faulted), and the user's own edits
        // are what the controls show. Values changed elsewhere (Ctrl+wheel brush size) appear when the page reopens.
        private bool CanWrite => Building;

        protected void SetChecked(PropertyManagerPageCheckbox c, bool v) { if (CanWrite && Changed(c, v)) c.Checked = v; }
        protected void SetChecked(PropertyManagerPageOption c, bool v) { if (CanWrite && Changed(c, v)) c.Checked = v; }
        protected void SetValue(PropertyManagerPageNumberbox n, double v) { if (CanWrite && Changed(n, Math.Round(v, 12))) n.Value = v; }
        protected void SetCaption(PropertyManagerPageLabel l, string t) { if (CanWrite && Changed(l, t ?? "")) l.Caption = t ?? ""; }
        protected void SetText(PropertyManagerPageTextbox b, string t) { if (CanWrite && Changed(b, t ?? "")) b.Text = t ?? ""; }
        protected void SetListSelection(PropertyManagerPageListbox l, short i) { if (CanWrite && Changed(l, i)) l.CurrentSelection = i; }

        private string _message;

        protected void Message(string text)
        {
            if (text == _message) return;
            _message = text;
            try
            {
                Page?.SetMessage3(text, (int)swPropertyManagerPageMessageVisibility.swMessageBoxVisible,
                    (int)swPropertyManagerPageMessageExpanded.swMessageBoxExpand, "MeshFit");
            }
            catch { /* page closing */ }
        }

        private void Run(string what, Action a) => Guarded.Run($"{_title} {what}", a);
        private bool Quiet => Updating || Building;

        // ------------------------------------------------------------------ IPropertyManagerPage2Handler9

        // SOLIDWORKS calls AfterActivation once the page is really on screen.
        private bool _activated;
        public void AfterActivation()
        {
            _activated = true;
            _activatedAt = DateTime.UtcNow;
            Guarded.Write($"{_title}: activated {(_activatedAt - _shownAt).TotalSeconds:0.00} s after Show");
        }

        /// <summary>Breadcrumb for each setting the user changes (the log then shows whether SOLIDWORKS delivered it).</summary>
        private void Log(int id, object value) =>
            Guarded.Write($"{_title}: control {id} = " +
                          (value is double d ? d.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture) : Convert.ToString(value)));

        public void OnClose(int reason)
        {
            _closeReason = reason;
            if (_codeClose) return;   // closed by MeshFit: nothing to create
            if (reason != (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Okay &&
                reason != (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Apply) return;
            bool pinned = false;
            // A SOLIDWORKS getter: read through Guarded.Run, which also contains an access violation.
            Guarded.Run($"{_title} pushpin", () => pinned = Page != null && Page.Pinned);
            Action work = null;
            Run("accept", () => work = Accept());
            if (work == null) return;
            // Build features only after SOLIDWORKS has finished closing (or keeping) the page.
            Addin.Post(() =>
            {
                Run("create", work);
                if (!pinned) return;
                if (_open) Run("refresh", AcceptedWhilePinned);   // SOLIDWORKS kept the pinned page open
                else Run("reopen", Show);                          // emulate Lock: reopen for the next feature
            });
        }

        public void AfterClose()
        {
            Guarded.Step($"{_title}: closed (reason {_closeReason})");
            _open = false;
            Page = null;
            _activated = false;
            if (Reopening) return;    // rebuilt in a moment: the mode goes on
            bool ok = !_codeClose && (_closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Okay ||
                                      _closeReason == (int)swPropertyManagerPageCloseReasons_e.swPropertyManagerPageClose_Apply);
            Run("close", () => Closed(ok));
        }

        public bool OnHelp() => false;
        public bool OnPreviousPage() => false;
        public bool OnNextPage() => false;
        public bool OnPreview() => false;
        public void OnWhatsNew() { }
        public void OnUndo() => Run("undo", UndoPressed);
        public void OnRedo() => Run("redo", RedoPressed);
        public bool OnTabClicked(int id) => true;
        public void OnGroupExpand(int id, bool expanded) { }
        public void OnGroupCheck(int id, bool check) { }
        public void OnCheckboxCheck(int id, bool check) { if (!Quiet) { Remember(id, check); Log(id, check); Run("checkbox", () => CheckChanged(id, check)); } }
        public void OnOptionCheck(int id) { if (!Quiet) { Remember(id, true); Log(id, "on"); Run("option", () => OptionChecked(id)); } }
        public void OnButtonPress(int id) { if (!Building) { Log(id, "pressed"); Run("button", () => ButtonPressed(id)); } }
        public void OnTextboxChanged(int id, string text) { if (!Quiet) { Remember(id, text ?? ""); Run("text", () => TextChanged(id, text)); } }
        public void OnNumberboxChanged(int id, double value) { if (!Quiet) { Remember(id, Math.Round(value, 12)); Log(id, value); Run("number", () => NumberChanged(id, value)); } }
        public void OnComboboxEditChanged(int id, string text) { }
        public void OnComboboxSelectionChanged(int id, int item) { if (!Quiet) Run("combo", () => ComboChanged(id, item)); }
        public void OnListboxSelectionChanged(int id, int item) { if (!Quiet) { Remember(id, (short)item); Run("list", () => ListChanged(id, item)); } }
        public void OnSelectionboxFocusChanged(int id) { }
        public void OnSelectionboxListChanged(int id, int count) { if (!Building) Run("selection", () => SelectionChanged(id, count)); }
        public void OnSelectionboxCalloutCreated(int id) { }
        public void OnSelectionboxCalloutDestroyed(int id) { }

        public bool OnSubmitSelection(int id, object selection, int selType, ref string itemText)
        {
            try { return AcceptSelection(id, selection, selType); }
            catch (Exception ex) { Guarded.Report($"{_title} selection", ex); return false; }
        }

        public int OnActiveXControlCreated(int id, bool status) => 0;
        public void OnSliderPositionChanged(int id, double value) { }
        public void OnSliderTrackingCompleted(int id, double value) { }
        public bool OnKeystroke(int wparam, int message, int lparam, int id) => false;
        public void OnPopupMenuItem(int id) { }
        public void OnPopupMenuItemUpdate(int id, ref int retval) { }
        public void OnGainedFocus(int id) { }
        public void OnLostFocus(int id) { }
        public int OnWindowFromHandleControlCreated(int id, bool status) => 0;
        public void OnListboxRMBUp(int id, int x, int y) { }
        public void OnNumberBoxTrackingCompleted(int id, double value) { }
    }
}
