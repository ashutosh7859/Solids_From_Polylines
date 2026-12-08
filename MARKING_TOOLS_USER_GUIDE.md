# Marking Tools User Guide

The Marking Tools are available from the Civil 3D **Solids** ribbon tab.
They can also be run by entering these commands in Civil 3D:

- `MARKING_PREP`
- `MARKING_PREP_BATCH`
- `MARKING_CURVES`
- `MARKING_SOLIDS`
- `MARKING_BLOCK`
- `MARKING_BLOCK_LAYER`

## MARKING_PREP

Use `MARKING_PREP` to prepare one set of lightweight polylines with one
continuous or dashed output rule.

1. Select the source lightweight polylines.
2. Choose **Continuous** or **Dash**.
3. For dashed output, enter the dash length and gap length in drawing units.
4. Confirm the operation.

The source polylines must use positive constant width and horizontal WCS
geometry. The source width becomes the marking width. Successful source
polylines are replaced by closed marking-boundary polylines on the
`Marking_Prep` layer.

Unsupported or invalid source polylines remain in the drawing and are colored
yellow. Overlapping straight segments are retained and colored magenta for
review. The command does not erase a source polyline unless boundary creation
succeeds.

General line and circular-arc segments use exact polyline offset and region
operations. Open paths produce capped boundaries. Closed paths produce inner
and outer loops. If a closed offset has a clear partial overlap, a planar
Boolean repair is attempted; if repair succeeds, the original is retained and
colored magenta for review. A single-arc dash uses concentric circular edges
and straight end caps. Only straight paths use the beveled-offset fallback;
a failed curved offset is not replaced by straight edges.

## MARKING_PREP_BATCH

Use `MARKING_PREP_BATCH` to assign continuous or dashed rules to multiple
groups in one operation.

1. Start the command and choose whether to process the current selection or
   all lightweight polylines in the current space.
2. Review the groups in the **Batch Polyline Preparation** dialog. Groups are
   organized by layer, source linetype, and source width.
3. Select the groups to include and choose **Continuous** or **Dash**.
4. For dashed groups, enter positive dash and gap lengths in drawing units.
5. Review the operation summary and confirm preparation.

The dialog is modeless, so users can continue navigating and inspecting the
drawing while it remains open.

### Dialog controls

- **Select Ready** selects all rows that contain processable polylines.
- **Clear All** clears both inclusion and row selection.
- **Apply output to rows** applies continuous/dash settings and dash/gap values
  to all currently selected rows.
- **Include** can be toggled for multiple selected rows at once.
- **Select** is available for each group and highlights that group's
  polylines in the drawing.
- **Refresh** rebuilds the group snapshot after drawing edits.

Changes to source objects mark the snapshot as stale. Preparation remains
disabled until the drawing is refreshed.

Continuous output disables and clears a row's dash and gap values. Dash and gap
values must be positive drawing units.

### Supported and excluded geometry

The batch workflow supports:

- Positive constant-width polylines.
- Uniform per-segment-width polylines.
- Open and closed paths supported by the offset and region operations.

The workflow reports or retains:

- Varying-width polylines as unsupported.
- Invalid or unsupported geometry.
- Polylines with overlapping straight segments.
- Geometry that does not pass the batch preparation checks.

Overlap checks run only among included groups. Unsupported entities remain
available for review and are not silently converted.

### Excel preparation profiles

Use **Export profile** to save the included rules to an Excel `.xlsx` file.
Use **Import profile** to apply saved rules.

Profiles match rules by **layer and source width**. Source linetype is ignored,
and source width is used only as a matching key. Source widths are stored as
text so exact matching values are preserved.

Rules for the same layer and width must agree during export. Continuous rules
store null dash/gap values; dashed rules store positive drawing-unit values.
Error-only groups and Include state are not stored.

Before applying an imported profile, the dialog previews matched and unmatched
rules. Import does not change unmatched rows.

## MARKING_CURVES

Use `MARKING_CURVES` to convert standalone circles and full ellipses into
closed lightweight polylines.

1. Select the circles or full ellipses to convert.
2. Enter a shared non-negative marking width in drawing units.
3. Choose whether to keep or delete each source curve.

Only horizontal circles and full ellipses are supported. A zero width creates
a zero-width centerline polyline. Circles use three exact arc segments;
ellipses use adaptive chord sampling based on the requested maximum deviation.
Unsupported curves are retained and reported.

## MARKING_SOLIDS

Use `MARKING_SOLIDS` to create 3D solids from prepared closed boundaries.

1. Enter the signed vertical thickness (positive above, negative below).
2. Select the marking-boundary polylines and choose how to handle nested boundaries if prompted.
3. In **Marking Solid Options**, select a finished-level TIN or enter a custom elevation.
4. To output blocks instead of loose solids, check **Group new solids into one block per layer** before clicking **OK**. The option is off by default. Existing solids, even on the same layer, are not included.

A custom elevation uses a horizontal extrusion. With a TIN, the command first
tries one sloping plane per marking. For an above-surface marking it first
tests the grade of the starting TIN triangle. If that doesn't fit, it samples
the outline and holes at vertices and roughly 4 m intervals or closer, plus
the bounding-box center when it lies inside the footprint. For **positive
thickness on a TIN**, before accepting a plane it checks for pavement
above the proposed underside, including ridges between samples and high points
inside the footprint. It raises the base by the required amount plus 1 mm
of display clearance, without changing the marking thickness. Negative
thickness still extends downward; a custom elevation is used as entered.

For above-surface markings, the command follows adjacent TIN triangles in
a narrow band along the marking. If the plane needs more than 10 mm of lift
or the band reaches a surface edge, it reuses those triangles to make one
local terrain solid and clips it to the original outline and holes. Curved
edges are retained and the base still has 1 mm of clearance. The solid volume
is checked against footprint area times absolute thickness.

The command summary reports solid creation time, planar fits, local terrain clips
and native terrain extraction attempts. Native extraction is the slower
fallback when local terrain geometry cannot be used.

For nested boundaries, choose whether to:

- Create the existing annular solid.
- Create the annular solid and a separately thickened inner solid.
- Skip nested groups while processing unrelated boundaries.

Open or non-horizontal polylines are skipped and retained. Boundaries are erased
only after successful solid creation. Failed or skipped boundaries remain in
the drawing and are colored yellow.

If an open polyline's extents contain or are contained by a closed boundary's
extents at the same elevation, press Enter (`Protect`) to retain the possible
incomplete pair. If the open polyline is unrelated, choose `ProcessClosed`
to skip the open polyline and process the closed boundaries normally.

## MARKING_BLOCK

Use `MARKING_BLOCK` to consolidate solids on a layer into a block.

1. Select one 3D solid.
2. The command collects all 3D solids directly in Model Space on that solid's
   layer.
3. The solids are replaced in place with one block reference.

The origin is used as the block base point. Created block names start with
`MARKING_LAYER_SOLIDS_`. If one layer contains more than one line-marking type,
consider preparing and consolidating those types in separate operations.

## MARKING_BLOCK_LAYER

Use `MARKING_BLOCK_LAYER` to assign selected block references to a layer.

1. Select the block references.
2. Choose an existing layer from the dropdown or enter a new layer name.
3. Optionally change the layers of the objects inside the blocks.

Changing block contents creates copied definitions for the selected instances,
so the contents of other insertions remain unchanged. Dynamic blocks and
external references are skipped. Nested dynamic blocks and external references
inside copied definitions are left unchanged.
