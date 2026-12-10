# ADR 0025: full Revit coverage, conventions for every new tool

Status: accepted.

## Context
Maintainer decision of 2026-11-29: BIMproxy must cover every usage an AI can be asked for in Revit, at least everything the
other Revit MCP servers offer, better and cheaper in tokens. The full-coverage work adds about 15
domains and well over a hundred usages. Without shared rules the tool list grows inconsistent: the acceptance tests
found points written `[x, y]` in some tools and `{x, y}` in others, and the AI (and the test itself) failed calls on
it. The first AI evaluations show that tokens go mostly into re-reading the context at each call, so fewer
and broader calls matter more than short descriptions.

## Decision
**Toolsets.** Core stays under its budget of 50 (ADR 0022) and is full, so every new tool goes to an optional
toolset reached through `run_tool` and `run_write_tool`: existing `architecture`, `structure`, `sheets`, `schedules`, `annotation`, `views`,
`qa`, plus `elements` (operations on elements), `families`, `parameters`, `materials`, `export`, `mep`, `coordination`,
`analysis`, `documents`. `describe_capabilities` stays grouped by toolset and short.

**One tool per usage, with options.** A variant is an argument, never a new tool: one `modify_elements` with an
operation (move, copy, rotate, mirror, array, align), one export tool with a format, one MEP curve tool with a kind
(duct, pipe, cable tray, conduit) when the Revit API allows it. A tool that acts on many elements takes a list and
counts them for the thresholds.

**Arguments are written the same way everywhere.**
- 2D points are `[x, y]` arrays in metres, project coordinates unless the description says otherwise (sheet
  coordinates for sheet positions); 3D points `[x, y, z]`. `PlanPoint` and `SheetPoint` are read from `[x, y]` and, for
  robustness, from `{x, y}`; they are written as `[x, y]`. A test refuses any input schema that asks for an `{x, y}`
  object.
- Lengths in metres, angles in degrees, colours `#RRGGBB`, transparency 0 to 100.
- Elements by 64-bit `ElementId`; categories by `OST_` name or a localized name; types by id, or family and type
  name when the tool says so.
- Every write takes `dryRun`, `modelVersion`, `idempotencyKey` and `confirm` (ADR 0020).
- Output points of existing read tools (geometry, locations) are still objects; they move to arrays in a later change,
  with the tool version raised.

**Files.** Tools that write files (exports, saved copies) or read them (families, links, CAD, shared parameters) only
use folders the user chose in the BIMproxy settings. Paths are normalized and checked against those folders before
use; file names coming from the model are sanitized; responses give paths relative to the chosen folder, the folder
itself through an alias. No file is ever overwritten without `confirm`.

**Revit dialogs.** A tool never leaves a modal dialog open: failures go through the failure preprocessor, and
operations known to raise dialogs that no preprocessor can silence are checked before (as for stairs) or
refused with a clear error. An error whose Revit dialog offers "Unjoin elements" (moving or rotating a joined wall) is
resolved that way, as the user would, and reported as a warning.

**Dry runs and idempotency.** A dry run does not reserve its `idempotencyKey`: the real call that follows with the
same key runs instead of failing with `idempotency_conflict`.

**Every new tool** comes with at least one evaluation task in `evals/tasks/`, a leak check of its tools, and checks
every Revit API member against the 2027 reference and down to Revit 2024.

## Consequences
- Earlier tools that take `{x, y}` objects now show `[x, y]` arrays in their schema; old calls with objects
  still work. No tool version change: no public release exists yet.
- `list_sheets` counts placed schedules in `placedViewCount`, so a schedule sheet no longer looks empty.

## Rejected options
- Accepting both forms in the schema (`oneOf`): longer schemas for every point, and the AI still has to choose.
- Objects `{x, y}` everywhere: more tokens in every call and every response, for no gain in clarity.

## Amendment: listed and full input schemas (2026-12-07)
- The conventions of this ADR (points as `[x, y]`, typed arguments, bounds as schema keywords) apply to the **full** schema
  returned by `describe_tool` and to the **listed** schema of `tools/list` alike; the tests run on both.
- An optional argument is documented as `"type": "string"` and not `["string", "null"]`: leave it out instead of sending null
  (the server still accepts null). A required argument keeps its union where null has a meaning (`set_parameters` value).
- An argument text does not repeat what the schema says: no `Required.`, no range already present as `minimum`/`maximum` or
  `minItems`/`maxItems`.
- Arguments of a core tool that only fine-tune the common use (offsets, flips, curtain-wall grids, rarely used output
  options) carry `[DescribeOnly]`; see the amendment of ADR 0022.
