# ADR 0020: Write pipeline

Status: accepted

## Context
The write pipeline lets the AI change the model.
ADR 0007 (permissions, thresholds) and ADR 0008 (undo) fixed the principles. This ADR fixes how every
write tool is built so that all write tools fit together. It also applies a lesson of the first acceptance tests:
clients do not reload their tool list during a conversation.

## Decision

### 1. One call, one pipeline
Every tool with risk `Write`, `Destructive` or `Script` derives from `RevitWriteHandler<TRequest, TData>`
(`src/BIMproxy.Revit/Tools/`), itself a `RevitToolHandler`. Its request derives from `WriteRequest`
(`idempotencyKey`, `modelVersion`, `dryRun`, `confirm`). The pipeline, in order, on the Revit main thread:

1. **Parse and resolve** the document (existing base), state guard, harvest sensitive values.
2. **Rehydrate aliases** in every string of the request marked as model text (§6). Unknown alias: `unknown_alias`.
3. **Model version**: when `modelVersion` is given and the document changed since, the call is refused with
   `stale_model_version` (hint: read again, then retry). When it is omitted, the call runs and the response carries
   the warning `model_version_not_checked`.
4. **Plan**: the handler's `Plan(call)` validates the arguments against the model without changing it and returns a
   `WritePlan`: the counted impact (`create`, `modify`, `delete` counts, and the kinds of elements deleted: view,
   sheet, level, family) and a human-readable one-line summary. Errors at this stage change nothing.
5. **Policy** (Core, `WritePolicy`, ADR 0007): from the risk, the plan and the thresholds, returns `Run`,
   `Confirm(reason)` or `Refuse(reason)`. `Confirm` goes to the server (§4) before anything is written.
6. **Apply** in one `TransactionGroup` named `BIMproxy: <tool> #<call id>`. Inside it, the handler's `Apply(call, tx)`
   opens as many `Transaction`s as it needs, each with the failure handler of §5. Before every change the handler
   records the inverse operation (§7) and the before values (§8).
   **Check** (ADR 0031): right after `Apply` succeeded and the change snapshot was taken, still inside the
   group (so before the rollback of a dry run or the assimilation), `RevitWriteHandler` computes the report of what the
   call touched (`WriteResult.check`). It reads only, is bounded by its own time budget, ignores cancellation and never
   throws (a failure gives `skipped: probe_failed`); it changes nothing else in the call. Steps of `execute_batch` get
   none: the batch gets one on its own snapshot.
7. **Dry run** (`dryRun: true`): steps 1 to 6 run, then the group is rolled back. The response is the same as a real
   call, with `dryRun: true` and no undo record. A dry run never asks for confirmation.
8. **Commit**: `TransactionGroup.Assimilate()`, so the user sees one Ctrl+Z entry. Any exception, cancellation or
   blocking failure: `RollBack()`; nothing is left half done.
9. **Respond**: `WriteResult<TData>` (§8), journal entry with the undo record, live highlight (§10).

### 2. Where each part lives
| Part | Project | Why |
|---|---|---|
| `WritePolicy`, thresholds, confirmation decision | Core | pure, unit tested |
| Confirmation round-trip (elicitation or error) | Server | only the server talks to the MCP client |
| Idempotency store | Core interface, SQLite in `BIMproxy.Audit.Sqlite` | kept with the journal |
| Circuit breaker | Server | sees every call, before Revit |
| Pipeline, failures, undo records, highlight | Revit | Revit API |

### 3. Thresholds (defaults, in `BimproxySettings`, editable in the window)
- delete more than 20 elements: confirm; modify more than 200 elements: the call becomes `Destructive` and asks;
- deleting any view, sheet, level or family: confirm;
- always confirm: delete a level, purge, save, close, synchronize with central.
A dry run is never subject to thresholds. `confirm: true` from the AI satisfies `Confirm`, never `Refuse`.

### 4. Confirmation round-trip
The Revit side returns `confirmation_required` with the plan summary (what, how many, reversible or not) in the
error details. The server then:
- if the client declared the `elicitation` capability: calls `McpServer.ElicitAsync` (ModelContextProtocol 2.4) with
  the summary and a single boolean "approve"; on accept, replays the call with `confirm: true` and the same
  idempotency key; on decline or cancel, returns `confirmation_declined` (new error code);
- otherwise: returns `confirmation_required` to the AI, whose hint says to ask the user in the conversation and
  retry with `confirm: true` and the same `idempotencyKey`.
The summary is built from Technical data only and goes through the egress filter like any response.

### 5. Revit failures and dialogs
`BimproxyFailureHandler : IFailuresPreprocessor` on every BIMproxy transaction:
- warnings in a documented allow-list (`docs/contributing/write-failures.md`, starting with duplicate instances, wall joins,
  room separation overlaps, slightly off axis) are deleted and returned to the AI as response warnings
  (`revit_warning`, with the Revit failure description and element ids);
- any other warning, and every error: `ProceedWithRollBack`; the call fails with `revit_failure` (new error code)
  carrying the failure description, severity and element ids;
- `DialogBoxShowing` during a BIMproxy call: never answered blindly; the call fails with `revit_dialog_open`.
Failure text comes from Revit: it is Technical data, and element names in it go through the egress filter.

### 6. Aliases on write
Request properties that end up as model text carry `[ModelTextInput]` (Contracts attribute). The pipeline replaces
every alias in them with its real value (`AliasTable.Rehydrate`). A token that looks like an alias (`^[A-Z]+_[0-9]+$`
inside word boundaries) but is not in the table: `unknown_alias`. Collision rule: a real text that already contains
an alias-shaped token is written as is only when the AI escapes it as `\PROJECT_1`. Responses never contain the
real value: written values are read back through the egress filter.

### 7. Undo after the fact (ADR 0008)
Each committed call stores an `UndoRecord` in the journal: created element unique ids, modified parameters and
locations with their before values, deleted elements (marked not restorable). `undo_action` (core, Write) and the
"Undo" button of the history apply the inverse in a new group `BIMproxy: undo #<call id>`. Refused with
`undo_conflict` (new error code) when an element changed after the action (change log), or when the
action deleted elements (hint: use Ctrl+Z in Revit).

### 8. Response
`WriteResult<TData>`: `data` (tool specific), `dryRun`, `summary` (one line), `created`, `modified`, `deleted`
(`ElementRef` lists, `DeletedElement` for deleted), `changes` (before/after of each changed value, capped at 200 with
a count), `undo` (`available`, or the reason it is not). Same envelope as reads: `modelVersion` after the change,
`untrustedFields`, `warnings`. ADR 0031 adds `check` (verification of what the write touched) and cuts `created`,
`modified` and `deleted` at 100 entries, with `createdTotal`, `modifiedTotal`, `deletedTotal` when cut.

### 9. Idempotency
Key = `idempotencyKey`, or a server hash of tool + arguments when absent (kept for the timeout of the tool plus one minute, see the amendment on the write pipeline). Stored with the
request hash and result (`IdempotencyStore`, 24 h expiry). Same key, same arguments: the stored result, marked
`replayed: true`. Same key, other arguments: `idempotency_conflict`. Same key still running: wait for it.

### 10. Live view
Decided in ADR 0021.

### 11. Toolsets
Clients do not reload their tool list during a conversation (ADR 0019 amendment). Every write tool for an everyday
request is in `core`: `set_parameters`, `delete_elements`, `undo_action`, `execute_batch`, levels, grids, walls, doors
and windows, views. Budget: the core tool list stays under 50 tools and each description under 900 characters
(checked by a test). Optional toolsets remain for later large families.

### 12. Errors added to the contract
`confirmation_required`, `confirmation_declined`, `revit_failure`, `undo_conflict`, `circuit_open`. Existing:
`stale_model_version`, `idempotency_conflict`, `unknown_alias`, `limit_exceeded`, `cancelled`.

## Consequences
- A write tool only writes `Plan` and `Apply`; everything else is shared and tested once.
- Dry run costs a real execution then a rollback: accurate, but as slow as the change itself.
- The document is marked modified by real writes, as expected; dry runs and refused calls leave it unchanged.

## Rejected options
- Dry run by simulation without touching the model: every tool would need a second implementation, and it would
  drift from the real one.
- Confirmation dialog in Revit by default: against the principle of no dialog by default, kept only as the optional approval mode.
- Undocumented undo APIs: rejected, only documented Revit transactions are used.

## Amendment: server hardening after the foundation audit (2026-11-30)
Decisions taken in `BIMproxy.Server`:
- **Confirmation belongs to the user (§4).** When the client supports elicitation, the server removes a `confirm`
  supplied by the AI before the call reaches Revit (top level, each `execute_batch` step, and the inner arguments of
  `run_write_tool`) and adds `confirm: true` back only after the user accepted the elicitation or approved in Revit.
  A client that cannot elicit keeps the old behaviour: the AI asks the user in the conversation and retries with
  `confirm: true`. "Approve in Revit" is unchanged and now applies whatever the risk of the tool: any
  `confirmation_required` with `approvalTarget: revit` (for example an export that would overwrite a file) goes
  through the approval flow.
- **Timeouts.** The default call timeout stays 120 s. Tools flagged `longRunning` in their descriptor (`export`,
  `find_clashes`, `model_statistics`, `audit_families`, `qa_check`, `execute_batch`) get 10 minutes
  (`BimproxyLimits.LongCallTimeout`). Every progress notification of a call restarts its deadline, so a long call that
  reports progress is not cut, while a silent one is. The timeout error of a write says the change may have been
  applied: read the model, then retry with the same `idempotencyKey`.
- **Write on a changed active document.** For a write without `documentId` (and not a dry run), the server asks Revit
  for the active document just before the write and compares it with the last one this session saw. If it changed, the
  write is refused once (`invalid_arguments`, hint: pass `documentId` or ask the user); the new active document becomes
  the baseline, so the retry proceeds. A replay of an already applied idempotent write is not checked.
- **Response size.** A read response above `BimproxyLimits.MaxResponseChars` (100 000 characters of text; corrected 2026-12-07, ADR 0030 study) is replaced by
  `limit_exceeded` with a hint to use a smaller `limit`, fewer `fields` or pagination. Write responses are never
  replaced: the change would already be applied.
- **Cursors** are bound to the call (ADR 0022 amendment).
- **Idempotency store (§9).** The in-memory store purges expired records on every `Put` and is capped (1000 records,
  16 million characters of results); the oldest records are evicted first.
- **Arguments** nested deeper than `BimproxyLimits.MaxArgumentDepth` (28) are refused with `invalid_arguments`.
- `execute_batch` is annotated `destructiveHint: true` (a batch may contain deletions).

## Amendment: write pipeline hardening after the foundation audit (2026-11-30)
Decisions taken in the add-in write pipeline:
- **Undo deletes only what the action created (§7).** Before `undo_action` deletes the created elements, `Plan` counts what
  Revit would delete with them (`Element.GetDependentElements`) and `Apply` previews the cascade in a rolled-back
  `SubTransaction` (`Document.Delete` returns it). Elements that the action did not create (a door placed on a created
  wall, a tag, a dimension) make the undo fail with `undo_conflict` (`reason: dependents_outside_record`, with the counts)
  before anything is deleted. `Plan` reports the real total as the delete count. Created elements that cannot be deleted
  (gone, or not deletable on their own) give an `undo_partial` warning; a record that cannot be marked undone gives
  `undo_record_not_marked`.
- **Nothing after the commit is an error (§1.9).** `OnCommitted`, the storing of the undo record and the undo
  availability are guarded: a failure becomes a warning (`post_commit_step_failed`, `undo_record_not_saved`) and undo is
  reported unavailable; the response stays a success because the change is committed.
- **Batch risk and undo (§3, §7).** Each step of `execute_batch` exposes its effective risk (the `DeclaredRiskHook` of its
  handler, which includes `RiskForFileOverwrite`); the batch is evaluated at the highest. Each step also reports why it
  blocks undo (the reason of its `BuildUndoHook`, or `not_undoable` when it saves no record). One blocking step makes the
  whole batch `Unavailable` with that reason and a `batch_undo_unavailable` warning naming the step: undoing only the
  other steps would leave a state nobody asked for. Creating a shared parameter definition is refused inside a batch
  (it changes a file that a failed batch cannot roll back).
- **A confirmation covers one plan (§4).** The `confirmation_required` details carry `planFingerprint` (counts, kinds
  of sensitive deletions, hash of the summary). The add-in remembers it for 10 minutes under the call id (a confirmation
  replays the same call) and under a hash of the request without `confirm`, `idempotencyKey`, `modelVersion` (an AI that
  retries with `confirm` starts a new call). When the call comes back confirmed (or approved in Revit) and its new plan is
  larger than the one that was shown (any count, or a new sensitive kind), it asks again instead of running.
  A `confirm` that follows no prompt of this session is still accepted (clients that cannot elicit).
- **Cumulative thresholds (§3).** Deletions and modifications that earlier writes made on the same document in a rolling
  window (`thresholds.cumulativeWindowMinutes`, default 10) are added to the plan before the thresholds apply, so a big
  change split into many small calls is confirmed. Dry runs, `undo_action` and calls that the user confirmed are not
  counted (the user already saw their size). The prompt shows the cumulative counts.
- **Open generation (§2, §7).** Each time a document is opened it gets a new generation; it is part of the epoch of the
  `modelVersion` token and stored in the undo record. A token or an undo record from a previous open of the same
  document (same id, counter back to zero) is stale (`stale_model_version`) or refused (`undo_conflict`,
  `reason: document_reopened`).
- **Approval that cannot be shown (§4).** If the approval card cannot be delivered to the BIMproxy window, the error is
  `revit_busy` with a hint to open the BIMproxy window, not `confirmation_declined`.
- **Idempotency (§9).** A dry run is never stored, replayed or counted as a conflict. A key derived by the server no
  longer depends on a clock bucket: it lasts for the timeout of the tool plus one minute (3 minutes by default, 11 for
  `longRunning` tools), so a retry after a timeout replays instead of applying the change twice. Calls answered without
  running the handler (replay, `idempotency_conflict`, invalid key) are journaled: one audit entry per call.
- **Undo from the History window (§7).** The click on Undo is the user's confirmation and, in "Approve in Revit" mode,
  their approval: the call carries `confirm: true` and a one-shot grant, so it never fails with `confirmation_required`.
- **Parameters without a value.** `RecordUndoParameter` records "no value" (`Parameter.HasValue` false); the undo clears it
  again with `Parameter.ClearValue` (shared parameters that hide when empty), sets a text parameter to the empty text,
  and otherwise keeps the value with an `undo_partial` warning.

## Amendment: a warning does not roll a write back (2026-12-10)
Section 5 is replaced for warnings (ADR 0037, section 1). An error still rolls the call back with `revit_failure`. A
warning is left in the document and returned in `warnings[]` (`revit_warning`) with its failure id and name; the list of
17 warnings is removed. `onWarning: "rollback"` (with `acceptWarnings`) gives the earlier behaviour for one call.
`docs/contributing/write-failures.md` holds the rule.
