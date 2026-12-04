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
    /// <summary>Task pane: creating surfaces, IGES export and projects.</summary>
    internal sealed partial class TaskPaneControl
    {
        // ================================================================== files / output

        private void LoadMesh() => LoadMesh(null);

        private void LoadMesh(Action after)
        {
            using (var dlg = new OpenFileDialog { Filter = "Meshes (*.stl;*.obj;*.ply)|*.stl;*.obj;*.ply|All files|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                double scale = Units[_units.SelectedIndex].scale;
                string file = dlg.FileName;
                MeshFit.Core.Mesh.TriMesh mesh = null;
                Run(() =>
                {
                    Report($"Reading {System.IO.Path.GetFileName(file)}", null);
                    mesh = MeshFit.Core.Mesh.MeshIO.Load(file, scale);
                    Token.ThrowIfCancellationRequested();
                    Report("Building the search tree", null);
                    _ = mesh.Bvh;
                    return $"Read {mesh.TriangleCount:N0} triangles.";
                }, background: true, title: "Loading mesh", then: () =>
                {
                    _addin.InstallMesh(mesh, file, scale);
                    SetTool(PaintTool.SmartFill);
                    SetStatus("Mesh loaded. Click or drag on a smooth area to paint the first region.");
                    after?.Invoke();
                });
            }
        }

        private bool CreateSurfaces(List<Region> regions, bool autoNext = true)
        {
            regions = regions.Where(r => r.TriangleCount > 0).ToList();
            if (regions.Count == 0) { SetStatus("No painted region to create a surface from."); return false; }
            ApplyFitSettings();
            if (!EnsureFitted(regions, ok => CreateSurfaces(ok, autoNext))) return false;

            var existing = regions.Where(r => _addin.FindFeature(r) != null).ToList();
            bool replace = false;
            if (existing.Count > 0)
            {
                var answer = MessageBox.Show(this,
                    $"{string.Join(", ", existing.Select(r => r.Name))} already {(existing.Count == 1 ? "has a surface" : "have surfaces")}.\n\n" +
                    "Yes = replace (delete the old surface feature)\nNo = keep the old one and add a new surface",
                    "MeshFit", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (answer == DialogResult.Cancel) return false;
                replace = answer == DialogResult.Yes;
            }
            Run(() => { using (_addin.KeepView()) return _addin.CreateSurfaces(regions, r => replace, Report); }, title: "Creating surfaces");
            bool created = regions.Any(r => r.FeatureName != null);
            if (autoNext && regions.Count == 1 && regions[0] == S.ActiveRegion && regions[0].FeatureName != null) AfterCreate();
            _result.Text = _status.Text;
            return created;
        }

        private void ExportIges()
        {
            var fitted = All().Where(r => r.Fit != null).ToList();
            if (fitted.Count == 0) { SetStatus("Fit some regions first."); return; }
            ApplyFitSettings();
            using (var dlg = new SaveFileDialog { Filter = "IGES (*.igs)|*.igs", FileName = "MeshFit surfaces.igs" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Run(() => { _addin.ExportIges(dlg.FileName, fitted); return $"Exported {fitted.Count} surfaces to {dlg.FileName}"; });
            }
        }

        private bool _lastSaveOk;

        private void SaveProject()
        {
            _lastSaveOk = false;
            if (!NeedMesh()) return;
            using (var dlg = new SaveFileDialog { Filter = "MeshFit project (*.meshfit)|*.meshfit" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Run(() => { _addin.SaveProject(dlg.FileName); _lastSaveOk = true; return "Project saved."; });
            }
        }

        private void OpenProject()
        {
            using (var dlg = new OpenFileDialog { Filter = "MeshFit project (*.meshfit)|*.meshfit" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                string file = dlg.FileName;
                (MeshFit.Core.Mesh.TriMesh, MeshFit.Core.Selection.RegionSet, MeshFit.Core.Project.ProjectFile.Header) project = default;
                Run(() =>
                {
                    Report("Reading project and mesh", null);
                    project = SwAddin.ReadProject(file);
                    return "Project read.";
                }, background: true, title: "Opening project", then: () =>
                {
                    _addin.InstallProject(project);
                    SetStatus("Project loaded. Use Fit all to recompute the surfaces.");
                });
            }
        }
    }
}
