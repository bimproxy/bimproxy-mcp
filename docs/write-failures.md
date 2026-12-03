# Revit write failure policy (`BimproxyFailureHandler`)

Every BIMproxy write transaction installs `BimproxyFailureHandler : IFailuresPreprocessor` with
`FailureHandlingOptions.SetClearAfterRollback(true)` (see `docs/adr/0020-write-pipeline.md` §5).

## Rules

1. **Identified strictly by `FailureDefinitionId` (`BuiltInFailures`), never by localized message text** (Revit language
   independence, ADR 0017).
2. **Allow-listed warnings** (`FailureSeverity.Warning` whose `FailureDefinitionId.Guid` is in the table below):
   deleted via `FailuresAccessor.DeleteWarning`, and returned to the AI in `warnings[]` with code `revit_warning`,
   egress-filtered technical description, and affected element ids.
3. **Any other warning and every error** (`Error`, `DocumentCorruption`, or non-allow-listed `Warning`):
   `FailureProcessingResult.ProceedWithRollBack`; the outer `TransactionGroup` rolls back completely and the tool fails
   with `revit_failure` carrying `failureId`, `severity`, egress-filtered `description`, and `elementIds`.
4. **Dialogs (`UIApplication.DialogBoxShowing`)**: observed only while a BIMproxy write call is running
   (`CallDialogWatch`). Dialogs are **never** answered or dismissed blindly; the write rolls back and fails with
   `revit_dialog_open`, leaving the dialog for the user. Outside BIMproxy calls, no handler is attached.

## Allow-listed harmless warnings

| `BuiltInFailures` member | Category | Why it is harmless to auto-delete and report |
|---|---|---|
| `BuiltInFailures.OverlapFailures.DuplicateInstances` | Duplicate instances | Placement creates identical instances in the same place; non-fatal and reversible, AI is warned with element ids so it can inspect or undo. |
| `BuiltInFailures.OverlapFailures.WallsOverlap` | Wall overlaps / joins | Overlapping wall geometry during multi-wall creation or modification; non-fatal, AI is warned with element ids. |
| `BuiltInFailures.JoinElementsFailures.CannotJoinElementsWarn` | Wall joins | Revit could not auto-join two touching elements; geometry remains valid, AI is informed via `revit_warning`. |
| `BuiltInFailures.JoinElementsFailures.JoiningDisjointWarn` | Wall joins | Attempted join on disjoint geometry; non-fatal informational warning. |
| `BuiltInFailures.OverlapFailures.RoomSeparationLinesOverlap` | Room separation overlaps | Overlapping room separation lines; non-fatal, reported to AI with element ids. |
| `BuiltInFailures.OverlapFailures.WallRoomSeparationOverlap` | Room separation overlaps | Wall overlapping a room separation line (common when drawing walls in a room-bounded model); non-fatal, reported to AI. |
| `BuiltInFailures.GeneralFailures.DuplicateValue` | Duplicate values | Two elements get the same value of a parameter Revit expects to be unique, such as a door Mark; Revit only warns, the user often does it on purpose, `qa_check duplicate_marks` finds them. |
| `BuiltInFailures.RoomFailures.RoomNotEnclosed` | Room not enclosed | A wall change leaves a room without a closed boundary (frequent when walls are edited, made non-room-bounding or undone); the room is kept and reported to the AI with its id. |
| `BuiltInFailures.InaccurateFailures.InaccurateWall` | Slightly off axis | Wall slightly off cardinal axis due to floating-point/unit conversion; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateLine` | Slightly off axis | Model/detail line slightly off axis; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateSketchLine` | Slightly off axis | Sketch line slightly off axis; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateGrid` | Slightly off axis | Grid line slightly off axis; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateLevel` | Slightly off axis | Level line slightly off axis; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateRoomSeparation` | Slightly off axis | Room separation line slightly off axis; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateRefPlane` | Slightly off axis | Reference plane slightly off axis; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateCurveBasedFamily` | Slightly off axis | Curve-based family slightly off axis; non-fatal, reported to AI. |
| `BuiltInFailures.InaccurateFailures.InaccurateBeamOrBrace` | Slightly off axis | Structural beam or brace slightly off axis; non-fatal, reported to AI. |
