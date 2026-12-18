# Revit write failure policy (`BimproxyFailureHandler`)

Every BIMproxy write transaction installs `BimproxyFailureHandler : IFailuresPreprocessor` with
`FailureHandlingOptions.SetClearAfterRollback(true)` (see `docs/adr/0020-write-pipeline.md` §5).

## Rules

1. **Identified strictly by `FailureDefinitionId` (`BuiltInFailures`), never by localized message text** (Revit language
   independence, ADR 0017).
2. **Warnings stay.** A `FailureSeverity.Warning` does not roll back: the transaction commits. The
   call returns it in `warnings[]` with code `revit_warning`, `failureId`, `failureName`, the description (filtered as free
   text) and all element ids; in a batch the message starts with `step N:`. The warning is recorded in
   the `check` report, and in `qa_check` `last_write` (problem `revit_warning_kept`). A dry run returns the warnings it
   met and changes nothing. The preprocessor deletes the kept warning from the failure list (`DeleteWarning`), because a left-over warning opens
   Revit's modal dialog; the warnings of the model state (overlapping walls, rooms in the same region) are still listed by
   `Document.GetWarnings()`, a warning Revit does not raise again is reported but not left in that list.
3. **Errors roll back.** Every error (`Error`, `DocumentCorruption`) returns `FailureProcessingResult.ProceedWithRollBack`; the
   outer `TransactionGroup` rolls back completely and the tool fails with `revit_failure` carrying `failureId`,
   `failureName`, `severity`, egress-filtered `description`, and `elementIds`. The one resolution applied without asking is
   "detach elements" (moving a joined wall).
   **Strict mode.** With `onWarning: "rollback"` every warning rolls the call back like an error, except the warnings
   whose name is in `acceptWarnings` (1 to 20 names). A name that Revit does not define is `invalid_arguments` with the three
   closest names. Both arguments are standard write arguments (not listed in `tools/list`); on `execute_batch` they are set
   once for all steps and a step that carries its own is refused.
4. **Dialogs (`UIApplication.DialogBoxShowing`)**: observed only while a BIMproxy write call is running
   (`CallDialogWatch`). Dialogs are **never** answered or dismissed blindly; the write rolls back and fails with
   `revit_dialog_open`, leaving the dialog for the user. Outside BIMproxy calls, no handler is attached.

## Failure names

`failureName` is the name of the member of `BuiltInFailures`, written `Class.Member` (for example
`RoomFailures.RoomsInSameRegionRooms`). The add-in finds all of them by reflection once per Revit session and keeps a table
keyed by `FailureDefinitionId.Guid`. A failure of another add-in has a GUID and no name (`failureName` is left out). Names
and GUIDs are stable across Revit languages; a name may be missing from an older Revit version.

## Worksharing: elements borrowed by another user (`element_owned_by_other`)

In a workshared model a write on an element that another user has borrowed (or that has a newer change in the central model)
is refused, never half done. Two layers give the same error:

1. **Check before the change.** `WriteContext.EnsureEditable` is called by every `RecordUndo*` method (and `CaptureUndoParameter`),
   on the element about to change, once per element and per call. It reads `WorksharingUtils.GetCheckoutStatus` and
   `GetModelUpdatesStatus` (both cached locally by Revit: no round trip to central) and asks the pure rule
   `ElementOwnership.Decide`. In a document that is not workshared it returns at once and makes no worksharing call.
2. **Revit's own refusal.** The local status can be out of date. When Revit itself posts `BuiltInFailures.EditingFailures.OwnedByOther`
   (owned by another user) or `OwnElementsOutOfDate` / `OutOfDateElements` (reload latest first), the blocking failure is mapped by
   `FailureClassifier.CreateBlockingException` to the same error, with the element ids Revit gives and no owner name.

Error `element_owned_by_other`: `details.reason` (`owned_by_other` or `out_of_date`), `details.elementIds` (20 at most),
`details.elementCount`, `details.owner` (the first owner by element id, a `Person` text: an alias at the Protected and Strict levels)
and `details.otherOwnerCount` when there are several. The pipeline rolls the transaction group back as for any error: the model is as
before and no undo record is saved. Hint: ask the owner to synchronize and relinquish (or reload latest in Revit), then retry.

BIMproxy calls `SynchronizeWithCentral`, `ReloadLatest`, `RelinquishOwnership` and `CheckoutElements` only in `central_model` (and
enables worksharing only in `save_document`), behind the "Synchronize with central" setting. Synchronize and enable worksharing also need
a human approval each time, and scripts are refused these calls (a test greps the product sources; only `central_model` and the Debug
fixture methods may call them). Borrowing: Revit itself borrows an element when a transaction changes it; if a dry run
or a rolled-back write leaves elements borrowed by the current user, BIMproxy does not relinquish them.

Write paths that reach an element without a `RecordUndo*` call (most deletions and type changes) are covered only by layer 2.
