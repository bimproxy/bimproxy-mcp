# ADR 0007: Permissions, thresholds and confirmations

Status: accepted (implemented; pipeline details in ADR 0020)

## Decision
1. Default: direct execution, no dialog in Revit, every action journaled and undoable.
2. Before executing a Write/Destructive/Script call, a **policy evaluator** in Core computes the decision from:
   risk level, counted impact (elements to create/modify/delete, from a dry run), thresholds (defaults: delete > 50
   elements, modify > 500, any deletion of views/sheets/levels/families, purge) and enterprise policy (planned).
3. Above a threshold, or for always-confirm operations (sync with central, save, close, delete levels):
   - if the client declared the MCP **elicitation** capability, the server asks the user through the client
     (short message: what, how many, reversible or not);
   - otherwise the call fails with `confirmation_required` and a hint telling the AI to ask the user, then retry with
     `confirm: true` (same idempotency key).
4. A modification count above the "modify" threshold automatically upgrades the call to `Destructive`.
5. Optional "Approve in Revit" mode (off by default, may be imposed by policy) adds an approval card in the window.
6. `Script` is refused until the user enabled it once in the settings (`script_disabled`).

## Open points (to verify when implementing)
Resolved: `McpServer.ElicitAsync` exists in ModelContextProtocol 2.4.0; the server checks `ClientCapabilities.Elicitation` and falls back to `confirmation_required` (ADR 0020 §4).
