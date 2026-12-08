# Solids From Polylines

AutoCAD Civil 3D .NET plug-in targeting `net8.0-windows`.

Build the ribbon-enabled version with:

```powershell
dotnet build SolidsFromPolylines.csproj -c Release
```

The generated bundle is `bin/Release/SolidsFromPolylines.bundle`. Copy the
entire `.bundle` folder into
`%AppData%\Autodesk\ApplicationPlugins`, then restart Civil 3D. It loads
automatically and creates a **Solids** ribbon tab with a button for each
command.

To build a commands-only DLL without creating ribbon buttons:

```powershell
dotnet build SolidsFromPolylines.csproj -c Release -p:EnableRibbon=false
```

This writes `bin/Release/NoRibbon/SolidsFromPolylines.dll` and does not create a
bundle. In Civil 3D, run `NETLOAD`, select that DLL, then enter commands by
name. If you prefer automatic startup for this build, add the DLL to Civil 3D's
trusted paths and configure it to load at startup; copying a DLL to an
arbitrary folder alone does not load it. The CAD host provides the AutoCAD,
Civil 3D, and .NET dependencies for either DLL build.

The ribbon-enabled DLL can also be loaded once with `NETLOAD`; it creates the
Solids tab when the ribbon is ready. Both builds expose the same commands:
`MARKING_PREP`, `MARKING_PREP_BATCH`, `MARKING_CURVES`, `MARKING_SOLIDS`,
`MARKING_BLOCK`, and `MARKING_BLOCK_LAYER`. Batch dialog actions are invoked
internally and do not register extra command-line command names.

For the current end-user workflow, see
[MARKING_TOOLS_USER_GUIDE.md](MARKING_TOOLS_USER_GUIDE.md).

## Commands

- `MARKING_PREP` creates closed marking-boundary polylines from selected
  lightweight polylines. Explicitly choose continuous or dash output; pressing
  Enter does not select a default. Dashed output asks for dash and gap lengths.
  The source polyline's constant/global width is used as the marking width.
  Boundaries are created on the `Marking_Prep` layer,
  which is created if needed. Selected lines with overlapping straight
  segments are retained and colored magenta for review. Other source polylines
  are erased only when boundary creation succeeds; failed inputs are retained
  and colored yellow. Circles converted by `MARKING_CURVES` use direct
  concentric-arc geometry for continuous and dashed output, avoiding the
  general offset and region-repair path.
- `MARKING_PREP_BATCH` prepares selected polylines or groups from the current
  space by layer, linetype, and width. Its modeless Windows Forms dialog lets
  users continue navigating the drawing, select a group's polylines for visual
  review, and refresh the table. Changes to source objects mark the snapshot
  stale; preparation stays disabled until refresh, which preserves settings for
  unchanged groups and leaves new groups unchecked. The dialog lets users
  include groups and choose continuous or dashed output, with dash and gap
  lengths for dashed groups. Select Ready highlights all processable groups;
  Ctrl/Shift row selections let users apply the toolbar output and dash/gap
  settings to multiple groups. Toggling Include on a selected row toggles all
  selected rows. Continuous output clears and disables that row's dash/gap
  cells. Excel `.xlsx` profile import/export stores output rules by layer and
  source width; linetype is ignored, and source width is only a match key.
  Source widths are stored as text to preserve their exact matching values.
  Same-layer/same-width rows must agree before export. Error-only groups and
  Include state are not stored; import previews unmatched rules and leaves
  unmatched rows unchanged. Continuous rules store null dash/gap values, while
  dashed rules require positive values in drawing units and are imported as-is.
  Unsupported widths and invalid geometry are summarized by reason; overlaps
  are checked only among included groups. Exceptions are retained for review,
  and a confirmation summarizes the operation before source polylines are
  erased. Closed-path offsets with a clear partial overlap are trimmed with a
  planar Boolean operation; the generated boundaries are kept, while the
  original is retained and colored magenta for review. Uniform per-segment
  widths are supported. Varying widths are flagged and skipped.
- `MARKING_CURVES` converts selected standalone circles and full ellipses into
  closed lightweight polylines and asks for a shared non-negative marking
  width in drawing units; zero creates a zero-width centerline polyline.
  Circles use three exact arc segments; ellipses use adaptive chord sampling at
  the requested maximum deviation. Only horizontal circles and full ellipses
  are supported. Choose whether to keep or delete each source curve;
  unsupported curves are retained and reported.
- `MARKING_SOLIDS` opens a Windows Forms picker for a finished-level TIN surface,
  selecting the first TIN by default, or lets you enable a custom elevation
  (default 0). Custom elevation uses a direct extrusion. On a TIN, the command
  first tries the nearby TIN grade, then samples the marking at roughly 4 m
  intervals when needed. Positive-thickness markings are lifted to maintain
  1 mm of clearance above the pavement. If one grade does not fit, nearby TIN
  triangles are reused to build and clip a local terrain solid; native bounded
  TIN extraction is retained as a last-resort fallback. Curved outlines, holes,
  signed vertical thickness, and the visual 10 mm fit tolerance are preserved.
  The form can optionally group **only the newly created solids** into one block
  per layer.
  When nested boundaries are detected, choose whether to create the
  existing annular solid (the Enter/default choice), create that solid plus a
  separately thickened inner solid, or skip nested groups while processing
  unrelated boundaries. Open or non-horizontal polylines are skipped and
  retained while other valid boundaries continue. If an open polyline's
  extents contain or are contained by a selected closed boundary at the same
  elevation, Enter (`Protect`) skips the possible incomplete pair. Choose
  `ProcessClosed` to ignore open polylines and process the closed selections. Boundaries
  are erased only after solid creation succeeds; failed or skipped boundaries
  are retained and colored yellow.
- `MARKING_BLOCK` prompts for one 3D solid, then collects all 3D solids
  directly in Model Space on that solid's layer. It replaces them in place
  with one block reference using the origin as the block base point; no base
  point is requested.
- `MARKING_BLOCK_LAYER` lets you select block references and choose an existing
  layer or type a new one in a dialog. It changes the selected references'
  layer. An optional checkbox also changes the contents' layers; definitions
  are copied for the selected instances so other insertions are unaffected.
  When changing contents, dynamic blocks and external references are skipped.
  Nested dynamic blocks and external references inside copied definitions are
  left unchanged.

General line and circular-arc segments are handled by AutoCAD's exact polyline
offset and region APIs during boundary preparation. Open paths produce capped
boundaries. Closed paths produce inner and outer loops. The preparation command
supports horizontal WCS polylines with positive constant width; unsupported or
invalid paths are retained and colored yellow.
If exact closed offsets partially overlap, preparation first tries a planar
Boolean repair when the generated loops are valid and unambiguous. Repaired
boundaries are created while the source is retained and colored magenta for
review. Other exact-offset failures use a beveled-offset fallback while
preserving the exact offset result whenever it is valid. The fallback keeps flat
ends on open paths and does not add round joins. If the repair and bevel
fallback cannot make valid boundaries, the source is retained and reported. If
a closed path's inner offset collapses at the requested width, the source is
retained instead of producing a filled boundary.

Codespaces runs Linux and cannot load the plug-in into Civil 3D. Load it into a
Civil 3D release whose managed host supports .NET 8 and validate runtime
behavior there.

## Development checks

Build both supported outputs from the project directory:

```powershell
dotnet build -c Release
dotnet build -c Release -p:EnableRibbon=false
```

The source repository excludes `bin/`, `obj/`, and Visual Studio user-state
files. The no-ribbon DLL is written under `bin/Release/NoRibbon/`; the ribbon
deployment is the `.bundle` directory under `bin/Release/`.
