# 09 · Status, open issues and backlog

State at commit `584c5d1` plus this handoff, on branch `ccr-d21e0b16-x4gm1v`. Published as GitHub
pre-release **v0.2.0** (see `docs/release-notes/v0.2.0.md`).

## Verification status

| Area | Verified by | Status |
|---|---|---|
| Core geometry (fitting, clean geometry, sketches, sections, segmentation, alignment, IGES) | xUnit tests (93 on 2026-12-03) on synthetic noisy data, plus reproductions at 660k and 11M triangles | ✅ Passing |
| Add-in compiles against SOLIDWORKS 2024 interop | Linux build + Windows CI | ✅ |
| Add-in loads, ribbon tab appears, mesh import works | User (SOLIDWORKS 2026 SP3.2): "I love the tab in the command manager"; the log shows the mesh installing | ✅ |
| Position Mesh (Align Scan) dialog | User log: NullReferenceException in `FillMateLists` | 🔧 Fixed in `584c5d1`, not re-tested |
| Region Groups / region creation | User: SOLIDWORKS crashed part-way through region creation (11M and 642k scans) | 🔧 Fix in `584c5d1`, **waiting for the user's test** |
| Surface Primitives / Extrusion / Revolution / Mesh Fit wizards | Never run in SOLIDWORKS (built after the last successful session) | ❓ Unverified |
| Mesh Sketch (plane selection, section preview, sketch + relations) | Never run in SOLIDWORKS | ❓ Unverified |
| Rectangle / Freehand selection, right-click paint menu, Delete to clear | Never confirmed by the user | ❓ Unverified |
| Pushpin = Lock behaviour of the pages | SOLIDWORKS behaviour for pinned add-in pages assumed; both paths handled | ❓ Unverified |
| Surface creation (analytic and B-spline), extrude and revolve features | Built in earlier rounds; the user hasn't reported results yet | ❓ Unverified |

## Immediate next step

1. Ask the user to install the CI build of `584c5d1` (or later) and repeat their test:
   - load `Microsoft Sculpt Keyboard.ply` (642k), open **Region Groups**, run Auto Segment;
   - then the 11M `fuse_mesh.ply`.
2. If SOLIDWORKS still closes:
   - get the end of `MeshFit.log` (the breadcrumbs show the last step, memory and GDI/USER counts)
     and the SOLIDWORKS crash report;
   - diagnose with document 07.
3. If it works, walk the user through a wizard (Surface Primitives on a fitted plane or cylinder) and
   Mesh Sketch, and collect feedback.

## Known issues and risks (most important first)

0. **SOLIDWORKS 2026 faults in PropertyManager control writes** (2026-12-04 log: `ListBox.Clear`,
   `Label.Caption` set, `Checkbox.Checked` set, inside page refreshes of Region Groups and Selection Tools).
   The page's controls were then switched off: the regions list stopped updating and the panel looked
   dead. Mitigations (unverified in SOLIDWORKS): page refreshes are paced (≥ 250 ms apart, none during a
   paint stroke); a user edit no longer makes the next refresh rewrite every control; Region Groups and
   Selection Tools rebuild themselves after a fault (up to 3 times). Each control change and button
   press now leaves a `<page>: control <id> = …` line in the log. Also fixed: a page opened while another
   MeshFit page was up was ignored by SOLIDWORKS and then stuck "open" forever (Extrusion Wizard behind
   Selection Tools); `ShowPage` now closes the other page first, and a page that never got
   `AfterActivation` is rebuilt on the next click.
   **Update (later on 2026-12-04):** faults kept coming at any time after the page was up, and a page
   rebuilt after a fault still delivered none of the user's edits. Pages now write their controls ONLY
   while being built (`PageBase.CanWrite`); live information (totals, active region, wizard selection
   and result, merge picks, extrusion direction) goes into the page message (`SetMessage3`, never
   faulted). Region Groups lost its region list, label and merge combo (the task pane lists regions);
   merging is a "Merge Regions" group that picks regions in the view (cyan, `Session.MergeRegions`).
1. **Region creation crash:** the fix is unconfirmed (see above).
2. **Classification time on huge scans.** Partly fixed (2026-12-03): classifying is off by default, and
   when on, Auto Segment classifies only the 200 biggest regions (`MaxClassifyRegions`); the rest are
   fitted when used (`EnsureFitted`, wizard preview). Not measured on the 11M scan yet.
3. ~~`ApplySegmentation` undo record built with LINQ.~~ Fixed: `RegionSet` undo records are parallel
   arrays and `UpdateCounts` uses an array (test: 1M-triangle step + undo under 2 s). Not re-measured
   on the 11M scan.
4. ~~`Session.FitAndGrow` mutated the `RegionSet` from a worker.~~ Fixed: `SnapshotForGrow` →
   `ComputeFitAndGrow` (worker, private owner copy) → `ApplyFitAndGrow` (UI thread, one undo step).
5. ~~Creating surfaces fitted missing regions on the UI thread.~~ Fixed: `EnsureFitted` fits them on a
   worker (Esc cancels), then creation continues on the UI thread. Same for reference geometry and
   the wizards.
6. **Rendering of 10M+ triangle scans:**
   - the mesh layer is a display list (copied into driver memory);
   - the paint layer is a display list too once it settles (two frames with the same paint, 200k+
     triangles; `DrawPaintLayer`); while painting it is drawn from client arrays, in batches.

   If frames are still slow, switch to VBOs (`glGenBuffers` via `wglGetProcAddress`), or draw a
   decimated proxy of the grey mesh.
7. **Rectangle/Freehand on huge scans:** one ray cast per candidate triangle (in parallel). A
   screen-wide box over millions of triangles can pause for seconds. Consider a depth-buffer
   visibility pass, or limiting candidates by screen-space binning.
8. **Mesh Sketch details to verify in SOLIDWORKS:**
   - which object `GetSelectedObject6` returns for a plane (`Feature` vs `IRefPlane`; both handled,
     the latter creates its own plane);
   - `sgMERGEPOINTS` and `sgTANGENT` applied with `AddToDB = true` geometry;
   - arc direction when the sketch is mirrored relative to the frame (handled by mid-point
     orientation);
   - H/V relations relative to the sketch axes.
9. **Unicode marks** (✔ ⚠ ○ ·) in PropertyManager list and label text: rendering not confirmed.
   Fall back to ASCII if the user sees boxes.
10. **The task pane duplicates many commands** from before the redesign: tabs Fit/Fillets/Output and
    the step bar. Deliberately kept: some tools exist only there (IGES export, fillet analysis
    buttons, zebra, mesh units). Trim it to the region list, reports and settings once the user has
    confirmed the PropertyManager workflow in SOLIDWORKS. The code is already split by area
    (`TaskPaneControl.*.cs`).
11. ~~Legacy aliases.~~ Removed (2026-12-03): `Cmd.ReverseEngineer`, the `Type*` commands and
    `FitAll`; the 3-argument `PaintTools.AutoSegment` is a thin call to the full one, and the task
    pane button uses the background `AutoSegmentRegions`.
12. **Old profile fitter** (`Refine` / `LinesAndArcs` / `MergeRedundant`) is kept only as a safety
    net for the chain fitter (wizards and Mesh Sketch). When it is used, `SketchProfile.FallbackReason`
    is logged and shown in the Result box. Remove it once user tests never show a fallback.

## Backlog: user-visible gaps against the reference tools

From `docs/workflow-comparison.html` and Design X features not yet implemented:

- **Mesh Sketch:**
  - *rotational* method (plane rotated about an axis);
  - draft-angle compensation;
  - several sections in one sketch;
  - choose which loops to keep.
- **Sweep / Loft / Pipe wizards.**
- **Output options** like Mesh2Surface: primitives as **reference geometry** (planes, axes) or
  **solid bodies**, not only surfaces.
- **Region tools:**
  - **Split** a region;
  - **Resegment** a selected region only;
  - "Extend To Sudden Change";
  - Line, Circle and Polyline selection shapes;
  - a "Visible only" toggle for the brush.
- **Accuracy Analyzer as a live panel** during all wizards (Design X style). Only the deviation map
  during Preview exists today.
- **Design X shortcut option:** Shift add, Ctrl remove, Alt + drag size, as an alternative to the
  user's current shortcuts.
- **Variable-size fillet feature from `FilletAnalysis`:** a SOLIDWORKS variable fillet from the
  measured radii along the spine.
- **Trim / knit** created surfaces into a solid, and symmetry mirroring of features about the
  detected symmetry plane.
- **STEP export** in addition to IGES.

## Data and environment facts worth remembering

- The user's scans:
  - `C:\Users\aem30\Downloads\fuse_mesh.ply` (11,085,595 triangles);
  - `D:\OneDrive - Pennsylvania College of Technology\26 Fall\Microsoft Sculpt Keyboard.ply`
    (642,507 triangles).
- **Defaults:**
  - tolerance 0.2 mm; smart-fill angle 8°; blend (fillet) radius 30 mm; auto-fill islands 500
    triangles;
  - Auto Segment crease angle 20° and smallest region 200 triangles;
  - freeform smoothing 1e-10; snap angle 1°; length steps 1/0.5/0.1/0.05/0.01 mm.
- **SOLIDWORKS 2026 SP3.2** is version 34.3.2 (`RevisionNumber()`), on 64-bit Windows 11 with an
  NVIDIA RTX 2000 Ada laptop GPU.
