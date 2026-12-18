# ADR 0031: verification after every write

Status: accepted (2026-12-08). The contract (section 3), the fact records (section 6) and the list limit (section 7) are
implemented. Amends ADR 0020 (write pipeline, §8 "standard result").
Numbers marked "to fix by measure" are starting values, not decisions.

## Context
A write tool answers with what it created, modified and deleted. It does not say whether the result is sound. A wall
drawn 2 cm short of the wall it should join, a duplicate, a wall 0.3 degrees off its grid or a room left open are
applied without a word, and nothing in the response tells the AI. Today the server instructions ask the AI to read
back what it made and to run `qa_check` after modelling: two to three more turns per modelling request (estimate, to
measure), and the AI only finds what it thinks of looking for.

The decision of 2026-12-07 makes "proven trust" the strong point of the product: every modification is verified,
undoable, confidential and measured. This ADR is the "verified" part.

## Decision

### 1. Every write response carries a short report on what the write touched
`WriteResult` gains one optional field, `check`. It is computed in the add-in, after the tool applied its changes and
before the transaction group is closed, from the elements the write touched and their close neighbours, and from the
warnings Revit raised during the write. A dry run goes through the same path and returns the same report for the
state it would produce, before anything is kept.

`execute_batch` returns one report for the whole batch (its steps return none). `execute_csharp` in write mode
returns the same report: expert mode is verified too.

### 2. The report informs, it never cancels
A report with issues never rolls the write back, never turns the response into an error and never asks for a
confirmation. The AI decides what to do with it; `undo_action` exists. The same holds for a failure of the
verification itself: if a probe or a rule fails or runs out of budget, the write is applied as if there were no
verification and the report says what was skipped.

### 3. Contract
```
check: {
  ok: boolean,              // true when no issue was found among what was examined
  checked: integer,         // touched elements examined
  issues: [                 // one entry per code, absent when empty
    { code: string,         // closed list, section 4
      count: integer,       // issues of this code found, may exceed the items listed
      fix: string,          // constant text written by BIMproxy, one sentence
      items: [ { ids: [integer], at: [x, y, z] | absent, measure: number | absent, detail: text | absent } ] }
  ],
  skipped: [                // absent when nothing was skipped
    { reason: string,       // closed list, section 5
      code: string | absent,// the rule concerned, absent when the whole verification is concerned
      checked: integer | absent, of: integer | absent }
  ]
}
```
- `check` is absent when no rule applies to anything the write touched and Revit raised no warning (for example a
  write that only changes views or sheets). The common healthy case costs about 30 characters: `{"ok":true,"checked":12}`.
- `ids` holds at most 5 element ids, the touched element first.
- `at` is a point in metres in the project frame (the frame of every other tool), never in shared coordinates.
- `measure` is one number whose meaning is fixed per code: a distance in metres or an angle in degrees (section 4).
- `detail` exists only for `revit_warning`: the text of the warning as Revit wrote it. It is the only text of the
  report that does not come from BIMproxy; it is a `ModelText` with the same data class that `qa_check` gives the
  warnings of `last_write` (`FreeText`), and it is declared in the untrusted fields of every write tool
  (`WriteModelFields.Base`, path `data.check.issues[].items[].detail`).
- Serialization: the serializer omits nulls, so an absent `check`, `at`, `measure`, `detail`, `code`, `checked` and `of`
  are absent from the JSON, and empty `issues` and `skipped` are null in the record (never `[]`). `at` is an array of
  three numbers, the compact form (the object `Point3D` of read tools is larger); decided 2026-12-08: write tools take points as arrays, so the AI can pass `at` straight back into a fix.
- Everything else is ids, codes, numbers and constant texts: nothing new to anonymize. The report still goes through
  the egress filter like the rest of the response.

### 4. Closed list of codes, first version
| Code | What is reported | `measure` |
|---|---|---|
| `revit_warning` | A warning or failure Revit raised during the write (source: the failures the write pipeline already captures, not `Document.GetWarnings`) | none |
| `duplicate` | A touched element has the same category, type and position as another element | none |
| `overlap` | A touched straight wall is collinear with another wall and they overlap along their length, on intersecting heights | overlap length, m |
| `wall_end_near_miss` | A free end of a touched straight wall would reach another wall if it were extended along its axis by a short distance | gap, m |
| `off_axis` | A touched straight wall is almost, but not exactly, parallel to a grid | angle, degrees |
| `room_not_enclosed` | A touched room is placed but has no area | none |
| `room_not_placed` | A touched room has no location | none |
| `host_missing` | A touched door or window has no host | none |
| `no_level` | A touched element of a level-based category has no level | none |

Starting tolerances, constants of the rules engine, to confirm on the trap tasks: near miss when the gap is between
1 mm and 0.50 m; off axis when the angle to the nearest grid direction is between 0.01 and 1.0 degree, walls shorter
than 0.20 m ignored; overlap when the axes are within 1 cm and 0.1 degree and the common length exceeds 5 cm;
duplicate with the default tolerance of `find_duplicates`.

An issue already reported by Revit for the same elements (`revit_warning`) is not reported a second time under
another code.

A code is added to this list only by an amendment to this ADR, with a trap task that shows the error it catches and
witness tasks that show it does not fire on correct work. A rule that lowers the success rate on the bench is removed.

Deliberately out of the first version: curved walls, vertical checks (heights, attachments: the section view of the
server instructions stays the tool for these), clashes between disciplines, naming and required parameters (these
are `qa_check`, on demand, on the whole model).

### 5. Budget
- At most **20 items** per report, all codes together; `count` keeps the totals. Codes are served in the order of the
  table above.
- Above a number of touched elements, the verification examines a **sample**: the first elements in id order, and
  says so in `skipped` (`reason: "sampled"`, `checked`, `of`). **500 touched elements** (measured on
  the large test model: reading 500 touched walls and their neighbours takes about 24 ms, 2.5 % of the 500-wall write).
- A time budget for the whole verification; when it is spent the remaining rules are skipped
  (`reason: "time_budget"`). **150 ms** (the probes never took more than 30 ms with the sample of 500; the
  budget leaves room for the rules and caps the worst case far below 0.5 s).
- `reason: "probe_failed"` when reading the facts failed; the write is not affected.
- These are constants. There is **no user setting** for the verification: it is always on. (The architecture plan
  reserved one setting; it is dropped, in line with "fewer settings".)

### 6. Where the code lives
| Part | Project | Content |
|---|---|---|
| Contract | `BIMproxy.Contracts` | `WriteCheck` and its records, the code and reason constants, the field on `WriteResult` |
| Facts | `BIMproxy.Core/Verification/VerificationFacts.cs` | Plain records, metres in the project frame: straight walls (axis ends, thickness, base and top, level, joined at start, joined at end, type), grid directions, rooms (placed, area), hosted instances (has host), level-based elements (has level), duplicate candidates, Revit warnings, and what was sampled |
| Rules | `BIMproxy.Core/Verification/` | Pure functions from facts to a `WriteCheck`. No Revit API, tested without Revit |
| Probes | `BIMproxy.Revit/Verification/` | Read the facts of the touched elements and of their close neighbours, and of nothing else |
| Wiring | `RevitWriteHandler` | After `Apply`, where the change snapshot is taken, before the group is rolled back or assimilated |

### 7. Size of the element lists in a write response
Found while preparing the read prefix of `execute_batch` (ADR 0030, stage 2): `created`, `modified` and `deleted` are returned whole. One write on 1,500
elements returns more than 100,000 characters of references, and above the response cap the server answers "applied,
but the response is too large", which hides a successful write behind an error.
Decision: each of the three lists is cut at **100** entries in the response sent to the AI, with the total given
next to it (`createdTotal`, `modifiedTotal`, `deletedTotal`, present only when the list was cut). The undo record, the
live view, the change log, the cumulative thresholds and the references between the steps of a batch keep using the
complete lists: only the response is cut. The step result a batch keeps for its references (`$<step>.created[150].id`)
is **not** cut; the per-step lists of the final `execute_batch` response are cut at **20** once every reference is
resolved (the batch lists above carry the rest). In `changes`, one change (same field, before and after) is listed 3
times at most; `totalChanges` counts them all. The complete list stays available through
`get_changes_since`.

### 8. Server instructions
Once the report is wired, the instruction to read back and to run `qa_check` after modelling is replaced by one
sentence on `check`. The section view for vertical matters stays. This change is kept only if the gate below passes.

## Gate
Series M of the bench (modelling tasks, with trap tasks), before and after the wiring:
1. every trap task succeeds in every pass after;
2. the success rate of the witness tasks does not drop;
3. tool calls per task go down.
If 1 fails, the missing rule is identified before anything is merged. If 2 or 3 fails, the change of the server
instructions is reverted first and the gate is run again. A gate overridden by the maintainer is recorded here.

**Gate (2026-12-08).** The baseline run left 0 errors on every trap task (3/3
each, `newIssues` 0): "errors left drop to 0" cannot discriminate. The gate applied is:
1. success equal or better than the baseline on the 8 trap tasks (3 passes) and the 5 witness tasks (1 pass);
2. errors left (`newIssues`) stay 0;
3. the gain to prove: mean tool calls per task and mean input tokens per task go down (baseline over the 13 tasks:
   14.87 tool calls, 328,644 input tokens), because the AI no longer reads back and runs `qa_check` after each write.
If 1 or 2 fails, the missing rule or sentence is identified before anything is merged; if 3 fails, the server
instructions commit is reverted and the gate is run again.

**Gate result: passed.** This is 29 runs after (claude-opus-5-5, the 8 trap tasks with 3 passes
and the 5 witness tasks with 1 pass), compared with the baseline:
1. success is equal: traps 24/24, witnesses 4/5 (evaluation `63-plateau-m4-floor` fails as before, no floor created);
2. `newIssues` is 0 on every run;
3. mean tool calls per task go from 14.87 to 13.18 (-11.4 %) and mean input tokens from 328,644 to 297,877 (-9.4 %) over
   the 13 tasks (traps -12.7 % and -10.7 %, witnesses -9.0 % and -6.6 %).
The server instructions change (section 8) is kept. At this baseline the AI made no error for the check to catch, so the
measured gain is fewer verification turns; that the check catches errors is shown by the integration tests.

**Observed in Revit 2027.** The check adds about 10 ms to a write of 200 walls on the Large model. Two cases
come to the AI as `revit_warning`, with Revit's own text, rather than under their own code: a room left open (Revit warns
that the room is not enclosed) and two identical walls (Revit warns that they overlap). This is the dedup of section 4:
the same elements are reported once. `create_room` refuses a point that is not enclosed, so a room becomes open only when
a later write opens its bay.

## Verified in Revit 2027
Observed with the Debug hook `bimproxy/dev/verification` (`observeGroup`) and the tests
`VerificationProbesInRevitTests` on the Building test model.
1. **Inside an open `TransactionGroup`, after the inner transactions were committed, joins and room areas are up to
   date.** Four walls forming a rectangle committed in one transaction and a room placed inside in a second one: still
   inside the group, `LocationCurve.ElementsAtJoin` gives the 8 ends joined and `Room.Area` (`SpatialElement.Area`) is
   22.04 m², the same values as after a third transaction that only calls `Document.Regenerate` and as after
   `Assimilate`. `Transaction.Commit` regenerates; nothing more is needed. The write pipeline can call the probes right after
   `context.ChangeLog.Snapshot()`, before the group is assimilated, without an extra transaction. The probes run inside the
   open group give the same facts (all ends joined, room area > 0).
2. **Dry run: same answer.** In a group that is rolled back afterwards, the readings before the rollback are the same
   (8 joined ends, 22.04 m²): what is read is the state the dry run would produce.
3. **A warning dismissed by the failure preprocessor stays in the captured failures.** Two identical walls created by one
   `create_wall`: the overlap warning is in `WriteContext.RaisedFailures` (seen through `qa_check last_write`, outcome
   `applied`, `revit_warning_handled`), with both wall ids; the probes return one `revit_warning` fact with these ids. The
   same warning is also still listed by `Document.GetWarnings` after the write: the captured failures stay the source,
   as decided, and `Document.GetWarnings` must not be used (it also holds the warnings of earlier work).
4. **Cost of the bounding-box filters**: one collector per touched element costs about 3 ms on the Large test model
   (4,140 walls): 1.6 s for 500 touched walls. The probes therefore query once per category on the union of the enlarged
   boxes and filter in memory: 500 touched walls then take about 24 ms, 1,500 about 65 ms (section 5).
5. Found on the way: `LocationPoint.Rotation` throws for rooms, areas and spaces ("not supported for the Element"); the
   probes build no duplicate candidate for spatial elements.

## Consequences
- One contract change on every write tool (an optional field, and three optional totals). No protocol version change:
  an older server ignores fields it does not know.
- A few more characters on every write that touches model geometry; fewer turns after modelling.
- `qa_check` stays: it checks the whole model on demand; the report checks what one write touched.
- False positives are the main risk: the AI could "fix" correct work. Hence few rules, chosen for their reliability,
  witness tasks without trap in the bench, and the removal rule of section 4.

## Alternatives considered
- **Roll back a write with issues.** Refused: a near miss can be intended, and a tool that undoes on its own
  judgement is not predictable.
- **A separate verification tool to call after writes.** That is today's `qa_check` instruction: it costs turns and
  depends on the AI remembering.
- **Verify the whole model after each write.** Too slow on large models and reports problems the write did not cause.

## Amendment of 2026-12-08: the code `off_charter`
The closed list of section 4 gains one code, served last: `off_charter`. A touched element (created by the write, or whose
type the write changed) uses a type that the practice charter does not allow for its category (ADR 0034). No measure; the
items hold the element ids, one item per category and type, and name no type. Fix: "Use a type allowed by the practice
charter (get_project_rules)." The rule costs nothing when the project has no charter, and it informs only (section 2): the
write is never refused or rolled back because of it. Fact added to section 6: `TouchedTypes` (id, category, type name of
the created elements and of those whose type changed), filled only when a charter exists.
