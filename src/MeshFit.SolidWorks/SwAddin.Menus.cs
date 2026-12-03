using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// MeshFit entries in the SOLIDWORKS right-click menu and its context toolbar. SOLIDWORKS calls the
    /// public callback methods below by name (see SetAddinCallbackInfo2); the enable methods return
    /// 0 disabled, 1 enabled, 3 enabled + checked, 4 hidden.
    /// </summary>
    public sealed partial class SwAddin
    {
        private static readonly swSelectType_e[] MenuSelectTypes =
        {
            swSelectType_e.swSelNOTHING, swSelectType_e.swSelFACES, swSelectType_e.swSelSOLIDBODIES,
            swSelectType_e.swSelSURFACEBODIES, swSelectType_e.swSelMESHSOLIDBODIES, swSelectType_e.swSelGRAPHICSBODY
        };

        // (menu text, command, hint, show on context toolbar)
        private static readonly (string text, Cmd cmd, string hint, bool icon)[] MenuItems =
        {
            ("Region Groups…", Cmd.RegionGroups, "Auto Segment the scan into regions and fix them", true),
            ("Surface Primitives…", Cmd.SurfacePrimitives, "Planes, cylinders, cones, spheres and tori from regions", false),
            ("Reference Geometry…", Cmd.ReferenceGeometry, "Reference planes and axes (cylinders, cones) from regions", false),
            ("Mesh Sketch…", Cmd.MeshSketch, "Section the scan with a plane and sketch lines and arcs", false),
            ("Flood Fill", Cmd.ToolSmartFill, "Click or drag to fill smooth areas", true),
            ("Paint Brush", Cmd.ToolBrush, "Drag to paint with the brush", true),
            ("Rectangle", Cmd.ToolRectangle, "Drag a box to select visible triangles", false),
            ("Freehand", Cmd.ToolFreehand, "Drag an outline to select visible triangles", false),
            ("Fill shell", Cmd.ToolFillShell, "Click to fill a whole connected piece", false),
            ("Fillet select", Cmd.ToolFillet, "Click a fillet/blend to select the whole band (curvature based)", false),
            ("Pick region", Cmd.ToolPick, "Click a painted area to make its region active", false),
            ("\"Stop painting@\"", Cmd.ToolOff, "Leave paint mode", true),
            ("Add (paint)", Cmd.ModeAdd, "Tools add triangles to the active region", false),
            ("\"Remove (unselect)@\"", Cmd.ModeRemove, "Tools remove triangles from the region", true),
            ("Undo", Cmd.Undo, "Undo the last MeshFit paint step", true),
            ("\"Redo@\"", Cmd.Redo, "Redo", false),
            ("New region", Cmd.NewRegion, "Start painting the next surface", false),
            ("Fill islands", Cmd.FillIslands, "Fill unpainted islands enclosed by the active region", false),
            ("Grow ring", Cmd.GrowRing, "Add one ring of triangles around the active region", false),
            ("Shrink ring", Cmd.ShrinkRing, "Remove the outer ring of triangles", false),
            ("Clean up paint", Cmd.CleanUp, "Remove stray specks, fill holes and smooth the jagged brush edge", false),
            ("\"Clear selection (Esc)@\"", Cmd.ClearRegion, "Unselect every triangle of the current selection (Undo restores it)", false),
            ("Brush bigger", Cmd.BrushBigger, "Increase the brush diameter (or Ctrl/Shift + wheel up)", false),
            ("\"Brush smaller@\"", Cmd.BrushSmaller, "Decrease the brush diameter (or Ctrl/Shift + wheel down)", false),
            ("Grow to fillets", Cmd.GrowToFillets, "Grow the region up to the adjacent fillets / feature lines", false),
            ("\"Trim fillets@\"", Cmd.TrimFillets, "Remove the part of the region that runs into adjacent fillets", false),
            ("Analyze fillet", Cmd.AnalyzeFillet, "Measure the radius along the selected fillet band (constant or variable)", false),
            ("\"Boundary to 3D sketch@\"", Cmd.BoundaryToSketch, "Create a 3D sketch of the active region's boundary curves", false),
            ("Optimize selection", Cmd.Optimize, "Try growing/shrinking/trimming the selection for the best fit", false),
            ("Fit + grow", Cmd.FitAndGrow, "Fit the active region and grow it over its surface", true),
            ("Create extruded surface (sketch)", Cmd.CreateExtrude, "Sketch the region's profile with lines and arcs and extrude it as a surface", true),
            ("Create revolved surface (sketch)", Cmd.CreateRevolve, "Sketch the region's profile with lines and arcs and revolve it as a surface", true),
            ("Next feature", Cmd.NextFeature, "Finish this region and start painting the next feature", true),
            ("Create surface", Cmd.CreateSurface, "Create the SOLIDWORKS surface for the active region", false),
            ("\"Create plane / axis@\"", Cmd.CreateReference, "Reference plane (flat region) or central axis (cylinder, cone) from the active region", true),
            ("Accuracy analyzer", Cmd.AnalyzeCad, "Colour the scan by its distance to the bodies in the part", false),
            ("Position mesh…", Cmd.PositionMesh, "Open the wizard that places the mesh relative to the part origin", false),
            ("\"Unload mesh@\"", Cmd.UnloadMesh, "Remove the mesh from MeshFit (offers to save the project)", false),
            ("Hide MeshFit surfaces", Cmd.HideSurfaces, "Hide all surfaces created by MeshFit", false),
            ("Show MeshFit surfaces", Cmd.ShowSurfaces, "Show all surfaces created by MeshFit", false),
        };

        private readonly List<(int selType, string name, string cb, string en, string hint)> _addedItems =
            new List<(int, string, string, string, string)>();
        private readonly List<int> _iconSelTypes = new List<int>();

        private void AddContextMenus()
        {
            var frame = _app.Frame() as Frame;
            string iconDir = Path.Combine(Path.GetTempPath(), "MeshFitIcons");
            Directory.CreateDirectory(iconDir);
            foreach (var sel in MenuSelectTypes)
            {
                int st = (int)sel;
                // Clear Selection sits on the main right-click menu (not in the MeshFit submenu) and on the
                // context toolbar, so it is always one click away.
                {
                    const string top = "Clear MeshFit Selection (Esc)", topHint = ",Unselect every triangle of the current MeshFit selection (Undo restores it)";
                    string cb = "OnMenu" + Cmd.ClearRegion, en = "OnMenuEnable" + Cmd.ClearRegion;
                    if (_app.AddMenuPopupItem3((int)swDocumentTypes_e.swDocPART, _cookie, st, top, cb, en, topHint, "") >= 0)
                        _addedItems.Add((st, top, cb, en, topHint));
                    if (frame != null)
                        frame.AddMenuPopupIcon3((int)swDocumentTypes_e.swDocPART, st, "MeshFit: Clear Selection (Esc)",
                            _cookie, cb, en, "", new[] { WriteMenuIcon(iconDir, Cmd.ClearRegion) });
                }
                foreach (var (text, cmd, hint, icon) in MenuItems)
                {
                    string name = text.StartsWith("\"") ? "\"MeshFit@" + text.Substring(1) : "MeshFit@" + text;
                    string cb = "OnMenu" + cmd, en = "OnMenuEnable" + cmd;
                    if (_app.AddMenuPopupItem3((int)swDocumentTypes_e.swDocPART, _cookie, st, name, cb, en, "," + hint, "") >= 0)
                        _addedItems.Add((st, name, cb, en, "," + hint));
                    if (icon && frame != null)
                    {
                        string img = WriteMenuIcon(iconDir, cmd);
                        frame.AddMenuPopupIcon3((int)swDocumentTypes_e.swDocPART, st, "MeshFit: " + text.Trim('"', '@'),
                            _cookie, cb, en, "", new[] { img });
                    }
                }
                _iconSelTypes.Add(st);
            }
        }

        private void RemoveContextMenus()
        {
            try
            {
                foreach (var (st, name, cb, en, hint) in _addedItems)
                    _app.RemoveMenuPopupItem2((int)swDocumentTypes_e.swDocPART, _cookie, st, name, cb, en, hint, "");
                var frame = _app.Frame() as Frame;
                if (frame != null)
                    foreach (int st in _iconSelTypes) frame.RemoveMenuPopupIcon((int)swDocumentTypes_e.swDocPART, st, _cookie);
            }
            catch (Exception ex) { Trace.WriteLine("MeshFit menu removal: " + ex); }
            _addedItems.Clear();
            _iconSelTypes.Clear();
        }

        private void Menu(Cmd c)
        {
            try { _control?.Execute(c); }
            catch (Exception ex) { Guarded.Report(c.ToString(), ex); }
        }

        private int Enable(Cmd c)
        {
            try { return EnableCore(c); }
            catch (Exception ex) { Guarded.Write($"Enable {c}: {ex}"); return 1; }
        }

        private int EnableCore(Cmd c)
        {
            if (!Session.HasMesh) return 4;
            switch (c)
            {
                case Cmd.ToolBrush: return Session.Tool == PaintTool.Brush ? 3 : 1;
                case Cmd.ToolSmartFill: return Session.Tool == PaintTool.SmartFill ? 3 : 1;
                case Cmd.ToolFillShell: return Session.Tool == PaintTool.FillConnected ? 3 : 1;
                case Cmd.ToolFillet: return Session.Tool == PaintTool.Fillet ? 3 : 1;
                case Cmd.GrowToFillets:
                case Cmd.TrimFillets:
                    return Session.Curvature != null && Session.ActiveRegion?.TriangleCount > 0 ? 1 : 0;
                case Cmd.ToolPick: return Session.Tool == PaintTool.PickRegion ? 3 : 1;
                case Cmd.ToolRectangle: return Session.Tool == PaintTool.Rectangle ? 3 : 1;
                case Cmd.ToolFreehand: return Session.Tool == PaintTool.Freehand ? 3 : 1;
                case Cmd.ToolOff: return Session.Tool == PaintTool.None ? 4 : 1;
                case Cmd.ModeAdd: return Session.RemoveMode ? 1 : 3;
                case Cmd.ModeRemove: return Session.RemoveMode ? 3 : 1;
                case Cmd.Undo: return Session.Regions.CanUndo ? 1 : 0;
                case Cmd.Redo: return Session.Regions.CanRedo ? 1 : 0;
                case Cmd.ClearRegion:
                    return Session.WizardActive && Session.WizardRegions.Count > 0 || Session.ActiveRegion?.TriangleCount > 0 ? 1 : 0;
                case Cmd.CreateSurface:
                case Cmd.CreateExtrude:
                case Cmd.CreateRevolve:
                case Cmd.FitAndGrow:
                case Cmd.FillIslands:
                case Cmd.GrowRing:
                case Cmd.ShrinkRing:
                case Cmd.CreateReference:
                case Cmd.CleanUp:
                case Cmd.Optimize:
                case Cmd.AnalyzeFillet:
                case Cmd.BoundaryToSketch:
                    return Session.ActiveRegion?.TriangleCount > 0 ? 1 : 0;
                default: return 1;
            }
        }

        private static string WriteMenuIcon(string dir, Cmd cmd)
        {
            string path = Path.Combine(dir, cmd + ".bmp");
            using (var bmp = CommandIcons.Render(cmd, 20)) bmp.Save(path, System.Drawing.Imaging.ImageFormat.Bmp);
            return path;
        }

        // ---- callbacks invoked by SOLIDWORKS by name (must stay public) ----
        public void OnMenuToolBrush() => Menu(Cmd.ToolBrush);
        public void OnMenuToolSmartFill() => Menu(Cmd.ToolSmartFill);
        public void OnMenuToolFillShell() => Menu(Cmd.ToolFillShell);
        public void OnMenuToolPick() => Menu(Cmd.ToolPick);
        public void OnMenuToolFillet() => Menu(Cmd.ToolFillet);
        public void OnMenuGrowToFillets() => Menu(Cmd.GrowToFillets);
        public void OnMenuAnalyzeFillet() => Menu(Cmd.AnalyzeFillet);
        public void OnMenuBoundaryToSketch() => Menu(Cmd.BoundaryToSketch);
        public void OnMenuAnalyzeCad() => Menu(Cmd.AnalyzeCad);
        public void OnMenuPositionMesh() => Menu(Cmd.PositionMesh);
        public void OnMenuUnloadMesh() => Menu(Cmd.UnloadMesh);
        public void OnMenuTrimFillets() => Menu(Cmd.TrimFillets);
        public void OnMenuToolOff() => Menu(Cmd.ToolOff);
        public void OnMenuModeAdd() => Menu(Cmd.ModeAdd);
        public void OnMenuModeRemove() => Menu(Cmd.ToggleMode);
        public void OnMenuUndo() => Menu(Cmd.Undo);
        public void OnMenuRedo() => Menu(Cmd.Redo);
        public void OnMenuNewRegion() => Menu(Cmd.NewRegion);
        public void OnMenuFillIslands() => Menu(Cmd.FillIslands);
        public void OnMenuGrowRing() => Menu(Cmd.GrowRing);
        public void OnMenuShrinkRing() => Menu(Cmd.ShrinkRing);
        public void OnMenuClearRegion() => Menu(Cmd.ClearRegion);
        public void OnMenuCleanUp() => Menu(Cmd.CleanUp);
        public void OnMenuOptimize() => Menu(Cmd.Optimize);
        public void OnMenuBrushBigger() => Menu(Cmd.BrushBigger);
        public void OnMenuBrushSmaller() => Menu(Cmd.BrushSmaller);
        public void OnMenuFitAndGrow() => Menu(Cmd.FitAndGrow);
        public void OnMenuCreateSurface() => Menu(Cmd.CreateSurface);
        public void OnMenuCreateExtrude() => Menu(Cmd.CreateExtrude);
        public void OnMenuCreateRevolve() => Menu(Cmd.CreateRevolve);
        public void OnMenuNextFeature() => Menu(Cmd.NextFeature);
        public void OnMenuHideSurfaces() => Menu(Cmd.HideSurfaces);
        public void OnMenuShowSurfaces() => Menu(Cmd.ShowSurfaces);

        public int OnMenuEnableToolBrush() => Enable(Cmd.ToolBrush);
        public int OnMenuEnableToolSmartFill() => Enable(Cmd.ToolSmartFill);
        public int OnMenuEnableToolFillShell() => Enable(Cmd.ToolFillShell);
        public int OnMenuEnableToolPick() => Enable(Cmd.ToolPick);
        public int OnMenuEnableToolFillet() => Enable(Cmd.ToolFillet);
        public int OnMenuEnableGrowToFillets() => Enable(Cmd.GrowToFillets);
        public int OnMenuEnableAnalyzeFillet() => Enable(Cmd.AnalyzeFillet);
        public int OnMenuEnableBoundaryToSketch() => Enable(Cmd.BoundaryToSketch);
        public int OnMenuEnableAnalyzeCad() => Enable(Cmd.AnalyzeCad);
        public int OnMenuEnablePositionMesh() => Enable(Cmd.PositionMesh);
        public int OnMenuEnableUnloadMesh() => Enable(Cmd.UnloadMesh);
        public int OnMenuEnableTrimFillets() => Enable(Cmd.TrimFillets);
        public int OnMenuEnableToolOff() => Enable(Cmd.ToolOff);
        public int OnMenuEnableModeAdd() => Enable(Cmd.ModeAdd);
        public int OnMenuEnableModeRemove() => Enable(Cmd.ModeRemove);
        public int OnMenuEnableUndo() => Enable(Cmd.Undo);
        public int OnMenuEnableRedo() => Enable(Cmd.Redo);
        public int OnMenuEnableNewRegion() => Enable(Cmd.NewRegion);
        public int OnMenuEnableFillIslands() => Enable(Cmd.FillIslands);
        public int OnMenuEnableGrowRing() => Enable(Cmd.GrowRing);
        public int OnMenuEnableShrinkRing() => Enable(Cmd.ShrinkRing);
        public int OnMenuEnableClearRegion() => Enable(Cmd.ClearRegion);
        public int OnMenuEnableCleanUp() => Enable(Cmd.CleanUp);
        public int OnMenuEnableOptimize() => Enable(Cmd.Optimize);
        public int OnMenuEnableBrushBigger() => Enable(Cmd.BrushBigger);
        public int OnMenuEnableBrushSmaller() => Enable(Cmd.BrushSmaller);
        public int OnMenuEnableFitAndGrow() => Enable(Cmd.FitAndGrow);
        public int OnMenuEnableCreateSurface() => Enable(Cmd.CreateSurface);
        public int OnMenuEnableCreateExtrude() => Enable(Cmd.CreateExtrude);
        public int OnMenuEnableCreateRevolve() => Enable(Cmd.CreateRevolve);
        public int OnMenuEnableNextFeature() => Enable(Cmd.NextFeature);
        public int OnMenuEnableHideSurfaces() => Enable(Cmd.HideSurfaces);
        public int OnMenuEnableShowSurfaces() => Enable(Cmd.ShowSurfaces);

        // ---- callbacks for the workflow commands in the context menu ----
        public int OnMenuEnableRegionGroups() => Enable(Cmd.RegionGroups);
        public int OnMenuEnableSurfacePrimitives() => Enable(Cmd.SurfacePrimitives);
        public int OnMenuEnableMeshSketch() => Enable(Cmd.MeshSketch);
        public int OnMenuEnableToolRectangle() => Enable(Cmd.ToolRectangle);
        public int OnMenuEnableToolFreehand() => Enable(Cmd.ToolFreehand);
        public int OnMenuEnableReferenceGeometry() => Enable(Cmd.ReferenceGeometry);
        public int OnMenuEnableCreateReference() => Enable(Cmd.CreateReference);
    }
}
