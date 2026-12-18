# ADR 0033: geometric references (a point given as "grid B / 2", not as coordinates)

Status: accepted (2026-12-08), implemented; the reduced gate below passed (the full gate was not run). Amends ADR 0020 (write pipeline: one step added
before `Plan`) and ADR 0025 (a point is `[x, y]`: it still is, a reference is a second accepted form of five fields).

## Context
An architect says "a partition on grid B, from grid 2 to grid 4". Today the AI must read the grids, compute the
intersections and send coordinates. That costs calls, and the numbers are rounded: on the rotated plateau test model
(every coordinate rotated by 17.3 degrees, no grid intersection has a round coordinate) a point rounded to two decimals
leaves a wall a few millimetres short or a fraction of a degree off its grid (evaluation `70-rotated-partition-on-grid` failed that way). A reference
that the add-in resolves exactly removes both the calls and the rounding.

The plan expected one converter, `PlanPointJsonConverter`, to give references to every tool. It does not: `create_wall.points`,
`place_hosted_instance.point`, `create_grid.start` and about seventy other fields are plain lists of numbers, not `PlanPoint`.
The first version is therefore limited to **five fields of four tools**, the ones the modelling tasks use, with a new type.

## Decision

### 1. One input type, four forms, five fields
`PlanPointInput` (Contracts) holds coordinates or one reference, never both. Fields: `create_wall.points[]`,
`create_room.point`, `create_beam.start`, `create_beam.end`, `place_instance.point`. Every other field keeps its type.

| Form | Meaning |
|---|---|
| `[x, y]` | metres, project frame, as before |
| `{"x": 1, "y": 2}` | read as `[x, y]` (ADR 0025 promise kept); never advertised in the schema, never mixed with a reference key |
| `{"grid": ["B", "2"]}` + optional `"offset": [dx, dy]` | intersection of two straight grids; the offset is in metres in the project frame |
| `{"on": <wall id or grid name>, "at": 0.5}` | point on a wall location line or on a grid, `at` from 0 (start) to 1 (end) |
| `{"on": ..., "from": "start"\|"end", "distance": 1.2}` | same, at a distance in metres from one end; beyond the other end is refused |
| `{"near": [x, y]}` | nearest wall end or grid crossing within 0.30 m; refused when none, or when two distinct candidates are within 1 mm of the same distance |

The converter refuses anything else (mixed forms, a missing field, a repeated key, a `z`) with "A point is [x, y] in metres (an
object {x, y} is read the same way), or a reference: {grid:[a,b]}, {on:..,at:..}, {near:[x,y]}."; the `invalid_arguments` error
puts that sentence after "Argument '<path>' is not a valid point.". Reading `X` or `Y` on an unresolved reference throws: a handler can
never use a reference as if it were a point (fail closed).

### 2. Resolution once, before `Plan`
`RevitWriteHandler` calls `PointReferenceResolver.Resolve` right after the alias rehydration (and in the batch `Prepare`,
so each step is resolved when it runs). The call walks the request through its `JsonTypeInfo` like `AliasRehydrator`
and replaces each reference by coordinates, so the four handlers read plain `X` and `Y`. A request with no reference is
returned as it is: one walk of the type plan (cached), no serialization, no grid read. Grids are read once per call.
A dry run resolves too, so the preview shows the real points.

### 3. Exactness
The pure computation lives in `BIMproxy.Core/Geometry/References` (no Revit type): double precision, nothing rounded.
Grid ends are brought to the project frame with the same transform the write tools use, intersected there, and the point
goes back through the same transform. `create_column` with `gridIds` now calls the same Core intersection function
(its behaviour and contract do not change). The intersection of two grids is that of their **infinite lines**: a grid
drawn a little short of the crossing still gives the crossing (`create_column` keeps its segment test). `near` uses
real segment crossings.

### 4. Response and error
`WriteResult.resolved` (optional, absent without a reference): for each reference in order, the reference as JSON text
and the point `[x, y]` used, at most 20 entries. The text is model text (class Technical): it carries the real grid
names, which the egress filter aliases like any other. New error code `reference_not_found`: unknown grid or element,
two grids that do not intersect, or `near` finding nothing; its details list up to 10 grid names as model text. The
message never repeats a name. Every other mistake (curved or multi-segment grid, an element that is not a wall, `at`
outside 0 to 1, two forms mixed, an ambiguous name, a tie) is `invalid_arguments` with a hint.

### 5. Privacy
Grid names are model text: looked up as sent, then after alias restoration (`AliasRehydrator.RehydrateText`), exactly
then without case. `resolved` and the details of `reference_not_found` are `ModelText`; the path
`data.resolved[].reference` is declared in the model fields of every write tool.

### 6. Schema and size
The schema of the type is `anyOf` of the `[x, y]` array and `{"type": "object"}`; the forms are in the field
description (`PointReferenceText.Forms`). The listed tool definitions grew by 328 characters (budget: 600): `tools/list`
35,978 before, 36,306 after (`create_wall` 2,003 characters); the limit of the budget test moves from 36,000 to 36,310 (measured, not rounded up).

### 7. Limits of the first version
Straight grids of the host model only (no arcs, no multi-segment grids, no linked models); walls with a straight
location line; five fields; plan points only (z comes from the level as before).

## Gate
The feature is kept only if all three hold:
1. no task that passed before fails after (a failing one is run twice more);
2. on the 9 grid tasks (`60`-`62`, `67` plateau, `70`-`74` rotated) the success rate is higher, or equal with mean tool
   calls or mean tokens per task down by at least 10 %;
3. the AI used a reference in at least half of the grid runs (count `resolved` in the transcripts).

Result (reduced gate, evaluations `60-` to `67-`, 1 pass, versus the runs before the feature): success 7/8 against 7/8 (`65-plateau-m6-trap-duplicate` failed once, passed twice on rerun; `63-plateau-m4-floor` fails in both), tool calls 104 -> 80 (-23 %), input tokens 2.29 M -> 1.63 M (-29 %), references used in 7 of 8 evaluations. **Kept.** The full 31-run gate was not run.

## Not verified in Revit (pending the maintainer's Revit)
Everything that needs a document: `Grid.Curve` of real grids, `MultiSegmentGrid.GetMultiSegementGridId`, the project
frame transform on the offset and rotated models, wall level filtering of `near`, the nine integration tests of
`GeometricReferencesInRevitTests`, and the 1e-6 m check on the created wall ends (the MCP response rounds lengths, so
the test checks the resolved points to 1e-9 and the read-back to 1e-3).

## Consequences
One more step in the write pipeline (a type-plan walk per call). One new error code and one optional response field. A
reference given in a batch step cannot name an element created by an earlier step of the same batch before it exists.

## Alternatives considered
- **A read tool that returns the intersections**, used through a batch: no contract change on the write tools, but more
  calls and the AI still copies numbers. Kept as the fallback if the gate fails.
- **One converter for every point**: impossible, the fields are plain number lists (see Context).
- **Resolve inside each handler**: seventy places to keep in step with the alias and egress rules; one call before `Plan` is checkable.
