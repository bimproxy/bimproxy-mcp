# ADR 0008: Undo strategy

Status: accepted (implemented; pipeline details in ADR 0020)

## Context
The Revit API cannot undo a specific committed transaction. `PostCommand(Undo)` is asynchronous and undoes the last
entry of the stack, which may not be BIMproxy's. Undocumented UI framework methods exist but are unsupported.

## Decision
- One AI action = one named `TransactionGroup` (`BIMproxy: <tool> #<call id>`), assimilated, so the user can also
  undo it with Ctrl+Z.
- **Immediate rollback** (preview, refusal, error, cancellation): `TransactionGroup.RollBack()`, reliable.
- **Undo after the fact** by inverse operations recorded before commit:
  parameter and simple geometry changes: previous values re-applied in a new transaction;
  creations: created elements deleted, after checking they were not modified since (change tracking);
  deletions: not restorable exactly. The UI says so and points to native Ctrl+Z; this is why large deletions require
  confirmation.
- **Conflicts**: if an affected element changed after the AI action (DocumentChanged), automatic undo is refused with
  an explanation.
- Undocumented methods: rejected for the main path; may be evaluated later as an experimental, disabled-by-default option.
