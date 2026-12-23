# ADR 0007: Permissions, thresholds and confirmations

Status: accepted (implemented; pipeline details in ADR 0020)

## Decision
1. Default: direct execution, no dialog in Revit, every action journaled and undoable.
2. Before executing a Write/Destructive/Script call, a **policy evaluator** in Core computes the decision from:
   risk level, counted impact (elements to create/modify/delete, from a dry run), thresholds (defaults: delete > 20
   elements, modify > 200, any deletion of views/sheets/levels/families, purge) and enterprise policy (planned).
3. Above a threshold, or for always-confirm operations (sync with central, save, close, delete levels):
   - if the client declared the MCP **elicitation** capability, the server asks the user through the client
     (short message: what, how many, reversible or not);
   - otherwise the call fails with `confirmation_required` and a hint telling the AI to ask the user, then retry with
     `confirm: true` (same idempotency key).
4. A modification count above the "modify" threshold automatically upgrades the call to `Destructive`.
5. "Approve in Revit" mode (on for new installs since 0.4.1, may be imposed by policy) adds an approval card in the window. When turned on,
   its sub-settings are those of the amendments below.
6. `Script` is refused until the user enabled it once in the settings (`script_disabled`).

## Open points (to verify when implementing)
Resolved: `McpServer.ElicitAsync` exists in ModelContextProtocol 2.4.0; the server checks `ClientCapabilities.Elicitation` and falls back to `confirmation_required` (ADR 0020 §4).

## Amendment (0.4): elements the session created
Elements created by the committed writes of an MCP session do not count in the delete and modify thresholds, in the call or in the cumulative window: deleting or modifying them is not asked about. Bounds: the set is kept in memory per session and per open of the document, by id and unique id; it is emptied when the session ends or the document is closed, and loses an element that is deleted or undone. Views, sheets, levels and families, always-confirm operations, the off-charter type check and the script refusal are unchanged. Only `delete_elements`, `modify_elements`, `set_parameters`, `modify_wall` and the totals of a batch fill the own counts; any other write is counted in full. The confirmation message and the plan summary give both numbers (ADR 0037, D-M2).

## Amendment (0.4.0): approval in Revit on by default for new installs
A new install (no settings file) approves destructive changes and scripts on the Revit card, not ordinary writes, with the
scope `needsHuman`: a call goes to the card only when a human is needed (above the delete or modify thresholds, the
session's own elements not counted; views, sheets, levels, families; always-confirm operations such as the purge), and
such a change goes to the card whatever its declared risk. The scope `all` sends every call of a destructive tool. Reason:
above the thresholds, a client without MCP elicitation receives `confirmation_required` and the AI can retry with
`confirm: true` by itself; the Revit card is the one channel the AI cannot answer. Existing settings files keep what they
had: no `approvalMode` section means off, no `destructiveScope` means `all`.

## Amendment (0.4.0): the session's own work is free to delete
A deletion whose removed elements (the requested ones and every dependent Revit takes with them) were all created by
committed writes of the session on this open of the document runs without confirmation and without a Revit card, whatever
their kind (levels, views, sheets and families included) and their number. One removed element that is not the session's
puts the usual rules back. Purge, save, close and the central model actions always confirm. The set of the session's
elements holds every element a write created, those Revit adds behind the scenes included (the elements the undo record
keeps). Each write response says how it was authorized (`authorization`: `direct`, `approved_in_revit`,
`confirmed_in_chat`, `own_elements`), so the client reports it as it was.

## Amendment (0.4.0, later the same release): approval in Revit stays off by default
By the user's decision, the main switch of "Approve in Revit" is off for new installs too; its sub-settings, used when the
user turns it on, stay: ordinary writes off, destructive changes on with the scope `needsHuman`, scripts on. Trade-off:
without the card, confirmations above the thresholds go through the client, by MCP elicitation when it supports it,
otherwise by the AI asking in the conversation (which it can also answer alone). The routing of every change that needs a
human to the card when the mode is on, the session's own work being free to delete and the `authorization` field stay.
The setting of central model actions is named "Synchronize with central" in the panel, in a group of its own.

## Amendment (0.4.1): the AI never deletes existing elements by itself
By the user's decision, a new install has "Approve in Revit" on with the scope `all`: the AI freely deletes what its session
created, and any deletion of another element waits for the user's click in Revit, whatever its number, the declared risk of
the tool or the privacy level. One card per call: a batch asks once. Ordinary writes do not ask. The scope `needsHuman`
stays available. Existing settings files keep what they had. This replaces the 0.4.0 defaults above.
The default thresholds go from 50 to 20 deletions and from 500 to 200 modifications. Only the deletions of the call itself
make it ask, not those of earlier calls in the window.
