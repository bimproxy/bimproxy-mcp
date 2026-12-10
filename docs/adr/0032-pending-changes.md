# ADR 0032: pending changes of the AI, kept or undone together

Status: accepted (2026-12-08), implemented. Extends ADR 0008 (undo strategy) and ADR 0020 (write pipeline, §7).
Points marked "to verify in Revit" are assumptions until the result is recorded here (see "Results").

## Context
Each write of the AI is one named transaction group, and it can be undone afterwards by its call id (`undo_action`,
ADR 0008). That works for one action. A real request is several writes: twelve walls, then doors, then tags. Today
the user who does not like the result must undo each action in the right order, from the history, or press Ctrl+Z
the right number of times without undoing their own work in between.

Decision D-1 of 2026-12-07 makes "proven trust" the strong point of the product: every modification is verified,
**undoable**, confidential and measured. Decision D-4 fixes the form: the changes of the AI are **pending** until the
user keeps them, with two actions, **Keep** and **Undo all**. No Revit design option, no copy of the model.

Revit cannot leave a transaction open between two calls: the model must be usable, saved and synchronized by the
user at any moment. So "pending" cannot be an open transaction. It is a list.

## Decision

### 1. The pending set
For each open document, BIMproxy keeps the ordered list of the writes of the AI that changed the model since the user
last kept them. One entry per committed write call: its call id, its tool, whether an undo record exists for it, and
the elements it touched. The list lives in memory, in `BIMproxy.Core/Writes`, tied to the document and to its opening
(`OpenGeneration`): closing the document drops it, as it already makes an undo by call id impossible.

A write enters the set when its transaction group is committed and it changed at least one element: every tool of
the write pipeline, a batch (one entry), and a script of the expert mode. A dry run, a refused write, a write with no
change and `undo_action` itself never enter. What the user does by hand in Revit never enters.

An entry leaves the set when:
- the user chooses **Keep** (the whole set is emptied);
- the set is undone together (section 3);
- that one action is undone by its call id, by the AI or from the history;
- the user undoes it with Ctrl+Z in Revit (to verify in Revit, see below);
- the document is synchronized with central: publishing the changes to the team is keeping them.

### 2. Keep
Keep empties the set. Nothing is written in the model, no transaction is opened, and nothing is sent to the AI. Each
action stays undoable by its call id from the history, as before this ADR. There is no "keep one, undo the others":
the choice is all or nothing, on purpose.

### 3. Undo all
One call undoes the whole set: `undo_action` with `scope: "pending"`. It goes through the write pipeline like any
write (dry run, thresholds, approval, journal) and replays the undo records of the set from the newest to the oldest
in **one** transaction group, named `BIMproxy: undo pending #<call id>`. The user sees one entry in the Undo list of
Revit and can redo it with Ctrl+Y.

It is atomic:
- before anything is changed, every record of the set is validated. If one cannot be undone, nothing is undone and
  the refusal names the first cause;
- a record cannot be undone when it holds deletions or has no undo record (ADR 0008), or when one of its elements
  was changed since by something else than the set itself. The changes made by the later writes of the same set, by
  BIMproxy undo groups and by BIMproxy actions already undone are not conflicts; a change made by the user is;
- if an inverse operation fails while the group is open, the pipeline rolls the group back. The model is as before
  the call.

After the commit every record is marked undone and the set is empty. With an empty set the call is refused
(`undo_conflict`, reason `nothing_pending`).

### 4. Contract
`undo_action` (the only contract change):
- request: `callId` becomes optional; new optional `scope`, closed list with one value, `pending`. Exactly one of the
  two is given, otherwise `invalid_arguments`;
- result: `undoneCallId` and `originalTool` are omitted for `scope: "pending"`; new `undoneCalls` (number of actions
  undone, 1 for an undo by call id); `deletedCreatedCount` and `restoredValueCount` are the totals;
- refusals reuse `undo_conflict` with the existing `reason` detail. New reasons: `nothing_pending`, `not_undoable`
  (an entry of the set has no undo record). The detail names the call id that blocks.
No write response changes: a write does not say that it is pending. The AI already receives `undo.callId`; one
sentence of the tool description says that `scope: "pending"` undoes everything the user has not kept.

### 5. What the user sees
One pill, at the existing top-right anchor, with three states and no setting (the texts are in `PendingPillText`):
1. **Working**: the AI is acting.
2. **Pending**: the number of elements the AI changed, with **Keep** and **Undo all**. The pill stays until the user
   chooses. Clicking the count shows the elements in the view for a few seconds (existing live-view highlight).
   The count is of elements the user can see and modelled: the category-less data elements that Revit touches on its own
   (system data) are never counted, nor listed in the `modified` list of a write response, so one wall is "1 change".
3. **Attention**: a sentence when something needs the user: an action failed, or the set cannot be undone together.
   In that second case the pill offers **Keep** and says to use Ctrl+Z in Revit; it never shows an Undo all that
   would be refused.
The "done" pill with its own Undo disappears: the pending state replaces it. Approval cards are unchanged.

The interface between the two lots is fixed here so that they can be coded at the same time. In `BIMproxy.Core`:
- `PendingChangesState`: document id, number of actions, number of distinct elements touched, the unique ids of
  these elements (at most 200, for the highlight), `CanUndoAll`, and a `BlockedReason` (`None`, `ContainsDeletions`,
  `NotUndoable`);
- `IPendingChanges`: `GetState(documentId)` (named `Get` in the draft; the analyzer rule CA1716 forbids that name), `Keep(documentId)`, and a `Changed` event carrying the document id;
- `IUndoActionRunner` gains `UndoPendingAsync(documentId, cancellationToken)`, which runs the call of section 3 as
  the user, on the same path as the existing undo from the history.
`CanUndoAll` is computed from what the set knows (deletions, missing record): it costs nothing. The full validation
runs when Undo all is asked; a refusal at that moment puts the pill in the Attention state with the reason.

### 6. What this ADR does not do
- No open transaction, no design option, no temporary copy (D-4).
- No choice per element or per action in the pill.
- No timer that keeps or undoes by itself. No setting.
- No restoration of deleted elements: ADR 0008 stands. A set that holds a deletion is kept or undone with Ctrl+Z.
- The set does not survive the closing of the document or of Revit.

## Gate
No bench run with AI: nothing the AI receives changes, apart from one sentence of one description, which stays under
the size gate of `tools/list`. The end criteria are integration tests in Revit 2027:
- three writes, then one Undo all: the model is identical to the model before the first write (same elements, same
  values), the Undo list of Revit shows one entry for the undo, Ctrl+Y brings the three writes back;
- three writes, the user changes one touched element by hand, Undo all: refused, nothing changed, the refusal names
  the element;
- two writes on the same element, Undo all: accepted (a change made by the set itself is not a conflict);
- a set with a deletion: `CanUndoAll` is false, the call is refused, Keep empties the set.
One measure is recorded, without a threshold for the first version: the time of Undo all for a set of 50 writes on
the large test model.

## Not verified in Revit (results recorded below)
- A transaction group that replays the inverse operations of several records appears as one entry in the Undo list
  and is redone in one Ctrl+Y.
- `DocumentChanged` after a Ctrl+Z of the user reports the operation (`TransactionUndone`) and the name of the
  transaction group, so that the entry can leave the set. If it does not, the entry stays and Undo all is refused by
  the conflict check: safe, but less clear. Record which.
- After a Ctrl+Y that brings back an action the user had undone by hand, the action is in the model and no longer
  pending. Accepted for the first version: the user acted on it.
- In a workshared model, the order of `DocumentSynchronizingWithCentral` and `DocumentSynchronizedWithCentral`
  (already observed by `RevitStateMonitor`), and that emptying the set on the second one is enough.
- The bounded change log (`ModelVersionTracker`) can lose the history of a long session: the conflict check then
  answers `history_unavailable` and Undo all is refused. Measure how many writes fit before that happens.

## Results
Run 2026-12-08 in Revit 2027 (limited window): the five integration tests of the gate pass (three writes then one Undo all
restores the levels exactly and marks the records undone; a user rename refuses everything and names the element; two writes
on the same element are undone together; a set with a deletion is refused and Keep empties it; undo by call id leaves the set
and a dry run of Undo all changes nothing). Found and fixed on the way: `delete_elements` saves no undo record, so the
recorder counts the deleted elements of the snapshot to tell a deletion from a missing record. The five points above that
need the user at the keyboard (Ctrl+Z, Ctrl+Y, the Undo list, synchronization with central) and the measure were **not run**;
what the code assumes for each:
1. One undo entry for the whole set: `Apply` replays every record inside the single group `BIMproxy: undo pending #<call id>`
   that the write pipeline opens and assimilates. Result: to record.
2. Ctrl+Z of the user: `PendingChangesRecorder` listens to `DocumentChanged` with `Operation == TransactionUndone` and removes
   the entries whose group name (`BIMproxy: <tool> #<call id>`) it finds in `GetTransactionNames()`. If Revit does not report
   it so, nothing is removed and the conflict check refuses Undo all. Result: to record.
3. Ctrl+Y of an action undone by hand: the entry is not re-added (accepted in the draft). Result: to record.
4. Synchronization with central: the recorder empties the set on `DocumentSynchronizedWithCentral`. Result: to record.
5. Bounded change log: the conflict check answers `history_unavailable` when the log lost the history since the oldest
   action of the set. Number of writes that fit: to measure.
6. Measure (50 writes, then one Undo all, large model): to record.

Where the code differs from the draft:
- `IPendingChanges.Get` is `GetState` (CA1716).
- `undo_action` for the whole set refuses with `undo_conflict` and the reasons `nothing_pending`, `not_undoable`, and the
  existing `contains_deletions`; the detail carries the call id that blocks.
- A write that runs without a transaction group (`UsesTransactionGroup` false: links, shared parameters in some modes) does not
  enter the set: `RevitWriteHandler` makes the one call only in the grouped path.

## Consequences
- The user answers one question after a request of the AI, whatever the number of writes: keep, or undo all.
- The audit journal needs no change: Undo all is one `undo_action` call, recorded like the others, and each record is
  marked undone by the existing store.
- The conflict check learns one more kind of change that is not a conflict (the same set). It is the delicate part of
  this design and has its own tests.
- A synchronization with central still publishes pending changes: BIMproxy cannot prevent it and does not try. The
  pill says so in a workshared model.
- The "show the pill" preference is removed: a pending set must never be hidden.

## Alternatives considered
- **A Revit design option per request.** The user would accept by making the option primary. Rejected by D-4: design
  options change how every view, schedule and tag behaves, many element kinds cannot live in one, and a firm that
  already uses options would see ours mixed with theirs.
- **A transaction left open until the user decides.** Not possible: Revit refuses a transaction that outlives the
  API call, and the user could neither save nor work meanwhile.
- **Undo by posting the Undo command the right number of times.** Rejected in ADR 0008 for one action; worse for
  several: it would also undo what the user did in between.
- **Keep or undo per action.** Possible later from the history, which already undoes one action. The pill stays a
  single choice.
