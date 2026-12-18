# ADR 0038: central model actions (reload latest, relinquish, synchronize)

Status: accepted (2026-12-13), implemented. Amends ADR 0020 (write pipeline) and ADR 0032 (pending changes).
Replaces the rule "BIMproxy never synchronizes, reloads or relinquishes".

## Context
Until 0.3 no BIMproxy code called `SynchronizeWithCentral`, `ReloadLatest` or `RelinquishOwnership`: a team action was left to the
user. A BIM manager who works with the AI on a workshared model still has to leave the conversation to publish. The decision of
the maintainer is to offer the three actions, with different protections because their effects differ.

## Decision
One tool, `central_model`, with `operation`:

1. **`reload_latest`**: loads the changes of others into the local copy. It publishes nothing. Allowed in normal mode, with the
   usual confirmation (`confirm`, or the approval card when "Approve in Revit" is on).
2. **`relinquish`**: gives back the elements and worksets the current user owns and has not changed (Revit's own rule of
   `WorksharingUtils.RelinquishOwnership`: what others own is ignored). Refused unless the user turned on the setting
   **Synchronize with central** (off by default, in the BIMproxy settings). Usual confirmation.
3. **`synchronize`**: publishes the local changes to the whole team. Refused unless the same setting is on. Every call needs a
   human approval in the BIMproxy window: the handler consumes the single-use grant the click issues (as `execute_csharp` does);
   the `confirm` flag of the AI is never looked at, and without a grant the call answers `confirmation_required` with
   `approvalTarget: revit`. A `comment` (1 to 300 characters, no control characters) is required and goes to the central model
   history. The tool never retries; a Revit failure is returned with the hint not to retry by itself. The tool description says
   that it publishes to the whole team and that BIMproxy cannot undo it.

4. **`save_document` mode `enable_worksharing`** (added the same day): it turns worksharing on and saves the model as the
   central model under a new name; the file changes for good and BIMproxy cannot undo it. It has the protections of
   `synchronize`: refused unless **Synchronize with central** is on (also in a dry run), and every call needs the human approval
   of the BIMproxy window (the single-use grant is consumed by the handler; `confirm` is ignored). `save_document` is not a
   batch step, so `execute_batch` refuses it.

Never inside `execute_batch` (the tool is not a batch step), chains (reads only) or scripts (the static checker refuses
`Sync*`, `Reload*`, `Relinquish*` members of the Revit API).

Refused for a model that is not workshared, detached, read-only, a family or a link. `dryRun` reports how many elements and
worksets the user owns (local status cache, no round trip).

### Privacy
The comment is free text. It is restored from aliases before it is sent to Revit, and it is returned as `FreeText`: at the
Strict level it goes through the same egress rules as other free text. Names of people never enter the result.

### Audit
The journal keeps the arguments (with the comment) and the response (with the counts of elements and worksets owned and, for
`relinquish`, the number given back). The approval decision is `approved-revit` for a synchronization.

### Not covered
- The Revit API gives no way to relinquish only some elements, and a dry run of another tool still borrows what it touches
  (docs/limits.md).
- `synchronize` empties the list of pending changes of ADR 0032: the changes are published.
- Cloud models: open and save are not offered (see docs/limits.md).

## Verified in Revit 2027
Not yet: the three actions are covered by `CentralModelInRevitTests`, which run reload latest and a real synchronization only on
the single-user worksharing fixture and never on a user file.
