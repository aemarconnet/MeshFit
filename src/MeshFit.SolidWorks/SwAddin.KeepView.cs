using System;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// Keeps the user's view while MeshFit builds sketches and features: SOLIDWORKS's "auto-rotate view normal to
    /// sketch plane" is switched off for the duration, and the view orientation, pan and zoom are put back after.
    /// </summary>
    public sealed partial class SwAddin
    {
        internal IDisposable KeepView() => new ViewKeeper(_app);

        private sealed class ViewKeeper : IDisposable
        {
            private readonly ISldWorks _app;
            private readonly IModelView _view;
            private readonly MathTransform _orientation;
            private readonly MathVector _translation;
            private readonly double _scale;
            private readonly bool _hadAutoNormal, _saved;

            public ViewKeeper(ISldWorks app)
            {
                _app = app;
                try
                {
                    _hadAutoNormal = app.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swAutoNormalToSketchMode);
                    if (_hadAutoNormal) app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swAutoNormalToSketchMode, false);
                    _view = (app.ActiveDoc as IModelDoc2)?.ActiveView as IModelView;
                    if (_view != null)
                    {
                        _orientation = _view.Orientation3;
                        _translation = _view.Translation3;
                        _scale = _view.Scale2;
                        _saved = _orientation != null && _translation != null && _scale > 0;
                    }
                }
                catch (Exception ex) { Guarded.Write("Keep view (save): " + ex.Message); }
            }

            public void Dispose()
            {
                try
                {
                    if (_hadAutoNormal) _app.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swAutoNormalToSketchMode, true);
                    if (_saved)
                    {
                        _view.Orientation3 = _orientation;
                        _view.Translation3 = _translation;
                        _view.Scale2 = _scale;
                        _view.GraphicsRedraw(null);
                    }
                }
                catch (Exception ex) { Guarded.Write("Keep view (restore): " + ex.Message); }
            }
        }
    }
}
