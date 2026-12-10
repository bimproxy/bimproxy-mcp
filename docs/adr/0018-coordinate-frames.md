# ADR 0018: Coordinate frames and geometry summaries

Status: accepted (2026-11-27).

## Context
Revit's API expresses all element geometry (`Element.get_BoundingBox`, `Element.Location`, `Element.get_Geometry`,
`BasePoint.Position`) in Revit's **Internal Origin** coordinate system, in internal decimal feet. Users and AI
assistants work in three distinct coordinate frames (`project`, `internal`, `shared`) and need metres and degrees
with an explicit north reference. Coordinate conversions must never be delegated to the AI.

## Decision

### 1. Three explicit coordinate frames
Every geometry tool declares its coordinate frame in both the response envelope (`units.coordinates`) and its payload
(`data.frame`, `data.units`):

| Frame | Origin | Axes / North reference | Revit transform from internal feet |
|---|---|---|---|
| `project` (default) | Project Base Point (`BasePoint.GetProjectBasePoint(doc).Position`) | Project North (`project_north`: +X Project East, +Y Project North, +Z Up) | `T_proj = Transform.CreateTranslation(-P_pbp)` |
| `internal` | Revit Internal Origin `(0, 0, 0)` | Project North (`project_north`) | `T_int = Transform.Identity` |
| `shared` | Active shared / survey coordinate origin (`doc.ActiveProjectLocation`) | True North (`true_north`: +X True East, +Y True North, +Z Up) | `T_shared = doc.ActiveProjectLocation.GetTotalTransform().Inverse` |

Notes:
- `BasePoint.GetProjectBasePoint(doc)` (`<since>2020.2</since>`) and `BasePoint.Position` (`<since>2019.2</since>`)
  return the Project Base Point's position in internal coordinates. Because Project Base Point axes are always aligned
  with Project North (the same orientation as the Internal Origin), converting internal → project is a pure translation
  by `-P_pbp`, matching `ListLevelsHandler` and `ListLinksHandler`.
- `ProjectLocation.GetTotalTransform()` (inherited from `Instance.GetTotalTransform`, `<since>2012</since>`) maps
  shared coordinates to internal coordinates; its inverse `T_shared = GetTotalTransform().Inverse` maps any internal
  point `p_int` to its shared coordinates `(EastWest, NorthSouth, Elevation)`, matching
  `ActiveProjectLocation.GetProjectPosition(p_int)` (verified in Revit 2027 on `BIMproxy-Test-Offset.rvt`).
- Lengths are converted with `UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.Meters)` and rounded with
  `Quantities.RoundLength` (4 decimal places = 0.1 mm).

### 2. Bounding boxes and rotations
- **Axis-aligned bounding box (`box`)**: `BoundingBoxXYZ.Transform` maps box-local coordinates into internal space.
  The combined transform `T_box = T_frame * box.Transform` is applied to all 8 corners of `[box.Min, box.Max]`; the
  axis-aligned `min` and `max` across the 8 transformed corners are returned in metres. Under a rotated `shared` frame,
  this produces the tight axis-aligned box in True North axes.
- **Rotations (`LocationPoint.Rotation`)**: Revit reports counterclockwise rotation in radians around +Z in internal
  space. To avoid sign ambiguity across frames, BIMproxy maps the internal unit vector `(cos r, sin r, 0)` through the
  linear part of `T_frame` (`OfVector`), takes `atan2(y, x)`, converts to degrees, and normalizes into `[0, 360)`
  rounded to 4 decimals (`0.0001°`), with explicit `angleReference` (`project_north` or `true_north`). Elements whose
  `LocationPoint.Rotation` throws `InvalidOperationException` (e.g. `Room`, `Group`, `AssemblyInstance`) omit
  `rotation`.

### 3. Compact curve summaries (no meshes or faces)
- `detail: "box"` (default) returns the bounding box only.
- `detail: "location"` adds `LocationPoint` (point + optional rotation) or `LocationCurve` (and `Grid.Curve` for datum
  grids).
- `detail: "curves"` reads `Element.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Coarse })`, traverses
  `Solid.Edges`, `Curve`, `PolyLine`, and nested `GeometryInstance`s (accumulating `currentTransform * instance.Transform`
  on `GetSymbolGeometry()`), and ignores `Mesh` and `Face` objects:
  - `Line` → `kind: "line"`, 2 points.
  - `Arc` (under a conformal transform) → `kind: "arc"`, `center`, `radius`, `start`, `end`.
  - Other curves / `PolyLine` → `kind: "polyline"`, tessellated and uniformly downsampled to at most 32 points while
    preserving exact start and end endpoints (`CurveSimplifier.DownsamplePolyline`).
- Extraction stops as soon as `maxCurvesPerElement` (default 200, max 2000) is reached, marking `truncated: true` on
  the element and attaching a `geometry_truncated` warning to the response.
- Elements with no model geometry return `"geometry": null` (explicitly serialized) with a stable `reason`
  (`element_type` or `no_geometry`).

## Consequences
- Pure transform, 8-corner AABB, rotation normalization, and polyline downsampling live in `BIMproxy.Core.Geometry` and
  are unit-tested without Revit; Revit adapters live in `BIMproxy.Revit.Geometry` and are integration-tested in Revit
  2027 against `BIMproxy-Test-Levels.rvt` and `BIMproxy-Test-Offset.rvt`.
- Future geometry/query/creation tools (`query_elements` bbox filter, typed creation tools) share `Point3D`,
  `BoundingBox3D`, `CurveSummary`, `CoordinateFrameTransform`, and `CoordinateFrameResolver`.

## Amendment 2026-12-07: real-world coordinates are withheld below the Open level (decision D-10)

Aliases hide names, addresses and people, but the exact position of the building on Earth would still leave in clear:
the shared coordinates of the base points, the offsets of the project locations, and geometry read in the `shared`
frame. With them the site is found in seconds. From this amendment, at the **Protected** and **Strict** privacy levels
no tool returns a real-world coordinate. At the **Open** level nothing changes. The `internal` and `project` frames are
untouched at every level.

### The rule
- `get_coordinates` and the result of `set_coordinates`: the shared `eastWest`, `northSouth` and `elevation` of the
  project base point and of the survey point, the internal `position` of the survey point, and the `eastWest`,
  `northSouth` and `elevation` of every project location are **absent** from the JSON (never zero, never rounded).
  Kept: the internal `position` of the project base point, `clipped`, `pinned`, element references, the angle to true
  north, location names (already aliased) and link data.
- `get_document_info`, `get_model_overview`: `coordinates.surveyPoint` is absent. `projectBasePoint`,
  `angleToTrueNorth` and `sharedCoordinatesAcquired` stay. The internal position of the survey point is withheld
  because, when the survey point sits at the origin of the shared system, it is the offset of the site.
- The `shared` frame of `get_element_geometry` is refused with the error `withheld_by_privacy` (hint: use `internal` or
  `project`, or ask the user), for reads and for writes: a write in the shared frame followed by a read in the internal
  frame would reveal the transformation. The refusal is made in one place, `CoordinateFrameResolver.Resolve`, which
  takes the privacy level and defaults to Protected, so a caller that forgets the level cannot leak. Nothing is changed
  in the model when a call is refused this way.
- Whenever at least one value was withheld in a response, the handler adds one warning,
  `real_world_coordinates_withheld`: the AI is told that the user can read the values in Revit or allow them by
  switching the level to Open. No warning at the Open level, none when nothing was withheld.

### Accepted residuals
- The **angle to true north** is kept on purpose: it is an orientation, not a position, and solar and orientation
  studies need it. It narrows the search of a site only marginally.
- **Exports written to disk** keep their coordinates: a file on disk is not sent to the AI.
- **An image of a view** can show coordinate text (a survey point tag, a spot coordinate). The capture filter treats
  images under ADR 0019, not this amendment.
- The shared coordinates can still be **written** with `set_coordinates` (`eastWest`, `northSouth`, `elevation`) and
  the placement `shared` of `manage_links` exists; neither returns a real-world value, but a write followed by a read
  of an internal position can reveal part of the transformation. Not changed here.

### Not built yet
A **reveal by the user** (a card in the BIMproxy panel that lets one answer carry the real values) is postponed to a
lot of its own: the existing approval card is built for modifications and replays the call with `confirm: true`, which
a read request does not accept.
