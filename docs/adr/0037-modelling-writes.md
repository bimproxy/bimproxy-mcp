# ADR 0037: modelling: warnings, own elements, scripts and modules, task report

Status: accepted (2026-12-17), implemented in 0.4.0. The script modules decision (section 4) was accepted by the maintainer
(2026-12-10), the others on 2026-12-09. Amends ADR 0007 (thresholds), ADR 0020
(write pipeline, section 5) and ADR 0027 (expert mode); extends ADR 0031 (verification).

## Context
The first real modelling session on 0.3.0 showed four things the earlier decisions did not foresee.

1. A write was cancelled because Revit raised a warning. A person who does the same in Revit keeps the change and
   sees the warning. The rule came from ADR 0020: any warning outside a list of 17 rolls back.
2. An agent that rebuilds what it just made was stopped four times by confirmation thresholds written to protect
   the user's work.
3. In expert mode a script learns nothing from a Revit failure, takes no data and cannot be reused.
4. At the end of a long task the user has the chat and nothing in Revit.

## Decision

### 1. A warning informs, an error rolls back
Status: implemented in the failure handler; the proof that no dialog waits for the user comes with the Revit run.

In every transaction of the write pipeline:

- **Error** (`Error`, `DocumentCorruption`): unchanged. Roll back; `revit_failure` with the failure id, the
  failure name, the severity, Revit's text and the element ids. The one resolution applied without asking stays
  "detach elements" (moving a joined wall).
- **Warning**: the transaction is committed and the write goes on, as for a user. It is
  returned in `warnings[]` (code `revit_warning`) with `failureId`, `failureName`, Revit's text (filtered as free
  text) and every element id, and it is in the `check` report of ADR 0031 and in `qa_check` `last_write`.
- **Strict behaviour on request**: a write accepts `onWarning` (`keep`, the default, or `rollback`) and
  `acceptWarnings` (failure names that do not roll back when `onWarning` is `rollback`). Both are standard write
  arguments marked `[DescribeOnly]`: every write tool takes them, `tools/list` does not grow. In `execute_batch`
  they are set on the batch and apply to every step.
- **Failure name**: the name of the member of `BuiltInFailures` (`RoomFailures.RoomsInSameRegionRooms`), found
  once by reflection and kept in a table keyed by GUID. Stable across languages and versions; the GUID stays.
  A failure of another add-in has a GUID and no name.
- **No dialog**: a warning left in the failure list of the transaction opens Revit's modal warning dialog and the next
  call fails with `revit_dialog_open`; `SetForcedModalHandling(false)` and `SetDelayedMiniWarnings(true)` do not prevent
  it. A kept warning is therefore recorded, then deleted from the failure list (`DeleteWarning`) so that no dialog
  waits for the user. Measured in Revit 2027: the warnings of the state of the model (`OverlapFailures.WallsOverlap`,
  `RoomFailures.RoomsInSameRegionRooms`) are still in `Document.GetWarnings()` after the commit; a warning that Revit
  does not raise again is reported to the AI but not left in that list.
- **Dry run**: the same warnings, read before the group is rolled back.

The list of 17 warnings of `docs/contributing/write-failures.md` is removed; rule 3 of that document is rewritten.

Why not keep the list and extend it: the list can only hold the warnings we already met. Each new one costs the
user a cancelled write. Revit's own rule is the one users know.

Why keep a strict mode: the success criterion of the school extension tasks is "zero warning on created elements". An agent that
wants this proof asks for `rollback` and reads the failure, instead of committing and repairing.

### 2. Own elements do not count in the thresholds
The pipeline keeps, per document and per MCP session, the set of unique ids of the elements created by writes of
that session since the document was opened (it already records them for undo). When a plan counts deletions and
modifications for the policy of ADR 0007:

- an element of that set is not counted, in the call and in the 10 minute window;
- every other element is counted as in 0.3;
- the plan summary and the confirmation message give both numbers ("197 deletions, of which 190 created by this
  session").

The set is in memory only, is emptied when the document closes or the session ends, and never crosses to another
session or document. A deletion still appears in the journal and in the pending changes like any other.

Limit, accepted: an element created by the session then edited by the user by hand is still "own". The user sees
every write in the activity feed and the pending changes, and Revit's undo holds each one.

### 3. Scripts: failures, changes, input, units
Status: implemented; the proof in Revit comes with the Revit run. `input` is a JSON object; trust belongs to the
document in front when "trust" is first used, and any other document asks once.

`execute_csharp` keeps everything of ADR 0027. It gains:

- **Failures**: the rule of section 1, applied to every transaction a script opens, through the same classifier.
  The result carries `failures`: for each, severity, failure id and name, Revit's text, element ids, and what was
  done (`kept`, `rolled_back`). `onWarning` and `acceptWarnings` work as for a tool. A script may still install
  its own `IFailuresPreprocessor` (already allowed); ours runs after it and reports what is left.
- **Changes**: the result lists the elements added, modified and deleted with the built-in category of each and
  the counts by category (the pipeline tracks them already; only the category is added).
- **`input`**: a JSON value, at most 256 KB, read in the script as `ctx.Input` (`JsonElement`). Alias tokens in
  its strings are restored inside Revit like the literals of the code, and only those the document's alias table
  knows.
- **Units**: the Revit API works in feet and radians, and a script is Revit code. `ScriptContext` gains
  `Metres(double)`, `ToMetres(double)`, `Degrees(double)`, `ToDegrees(double)`. Nothing is converted silently.
- **Trust per document**: `trust` is given for the document named on the card; the first script on another
  document asks again.
- **Large deletions**: after a write script ran and before its group is kept, the deletions of elements the
  session did not create are compared with the deletion threshold. Above it, the group is rolled back and the
  call answers `confirmation_required` with the counts, in `ask` and in `trust` mode alike.

Anonymization is unchanged: code, input and module hold aliases; real values exist only inside Revit; every
string of the result, of the log and of a failure leaves through the `EgressFilter`; at Strict the result is
masked as a whole. The honest limit of ADR 0027 stays (a script can transform a value before returning it), which
is why the switch belongs to the user.

### 4. Script modules (replaces the earlier refusal of stored scripts)
Accepted by the maintainer on 2026-12-10. Status: implemented (tool `manage_script_modules`, `module` of `execute_csharp`, store `modules` beside the settings, list in the expert page of the panel); the proof in Revit comes with the Revit run. A save is always approved on a card that shows the code, a module file is signed with the key of the expert settings and re-checked with its SHA-256, every run is compiled and checked again and approved like a new script.

A module is a script with a name, a purpose and a declared mode (`read` or `write`), kept on the user's disk.

- **Saving** needs the user: `manage_script_modules` `save` shows the approval card with the code, in every mode
  including `trust`. Nothing is stored before the click.
- **Storage**: `%LOCALAPPDATA%` beside the settings, one file per module, signed like the `expert` section of the
  settings (ADR 0027, section 3 bis). The record holds the code, the SHA-256 of the code, the date and the mode.
  A file whose signature or hash does not verify is ignored and reported.
- **Visible**: the panel lists the modules (name, purpose, date, code on demand) and deletes them. A module
  cannot be changed: saving the same name with other code is a new approval.
- **Running**: `execute_csharp` with `module` (a name) instead of `code`, plus `input`. The server compiles and
  checks the stored code again with the user's settings of that moment, so a module saved when files were allowed
  does not run with files once they are not. In `ask` mode the card says "module approved on ..., unchanged" and
  shows the code on demand; in `trust` mode it runs like any trusted script.
- **Never a tool**: a module adds nothing to `tools/list`, to `describe_capabilities` or to any description. The
  AI learns the modules with `manage_script_modules` `list`.
- **Limits**: 50 modules, 64 KB each. Module names and purposes are written by the AI: they are shown to the
  user, and returned to the AI as `FreeText`.

What made the earlier decision say no was a script running later without review. Here the user reviews it when it is saved, sees
it afterwards, and each run passes the same gate as a new script.

### 5. Task report in Revit
`report_task` (risk View, optional toolset `qa`): `title`, `outcome` (`completed`, `failed`, `cancelled`),
`summary` (one line), `body` (a small Markdown subset: headings, lists, bold, tables) and links to elements,
written `[label](element:<id>[,<id>...])`. One report per `taskId`; sending it again replaces it.

- The add-in shows it in the panel, section "Reports". A link selects the elements and zooms on them, with the
  code of `show_elements`.
- The text comes from the AI and holds aliases. The add-in restores them locally, so the user reads real names.
  The response holds only the report id and the links that could not be resolved. Nothing of the model goes back.
- The body is rendered as text and links only: no HTML, no image, no external link.
- Reports are kept with the session history, on the user's disk, under the retention of the journal.
- The model is not changed and no undo entry is made.

### 6. Sizes
`tools/list` stays under its ceiling of 36,325 characters and at 27 tools. New arguments of core tools are `[DescribeOnly]`. The limit
of `describe_capabilities` for 0.4 is baseline + 20 %; a new tool is 6,000 characters at most and
an existing one its size + 10 %, as in ADR 0036 section 4.

## Rejected options
- **Extend the list of harmless warnings**: see section 1.
- **Ask the user at each warning**: a dialog per warning stops the agent and teaches nothing; Revit does not ask
  either.
- **Raise the thresholds for everybody**: it would weaken the protection of the user's elements to solve a
  problem that only concerns the session's own.
- **Convert a script to metres**: the Revit API cannot be wrapped, and half-converted code is worse than feet.
- **Modules as tools**: a tool whose code the user never chose to list is what the earlier decision refused; it would also grow
  the tool lists.
- **A report written into the model** (a text note, a schedule): it changes the user's file and mixes the AI's
  words with the project's data.

## Consequences
- `docs/contributing/write-failures.md`, ADR 0020 section 5 and ADR 0007 are amended accordingly.
- A write can now leave a warning in the model. The response says so each time, the `check` report counts it, and
  `qa_check` finds it by element.
- Expert mode gains a store on disk: one more thing to sign, to list in the panel and to cover in the threat
  model (`docs/security/threat-model.md` is updated with it).
