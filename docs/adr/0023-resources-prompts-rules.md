# ADR 0023: MCP resources, prompts and project rules

Status: accepted.

## Context
BIMproxy offers read-only MCP resources and task prompts in French and English, and an optional project
rules file. The MCP SDK 2.4.0 provides `ListResourcesHandler`, `ReadResourceHandler`, `SubscribeToResourcesHandler`,
`ListPromptsHandler` and `GetPromptHandler` (checked in `ModelContextProtocol.Core.xml`).

## Decision
### Resources
- URIs `bimproxy://active/{name}` (active document, listed by `resources/list`) and `bimproxy://document/{documentId}/{name}`
  (resource templates) for: `levels`, `grids`, `families`, `types`, `views` (views and view templates), `rules`.
  `project-parameters` waits for a matching read tool; `view-templates` is covered by `views`.
- A resource read is the matching read tool called with fixed arguments (`limit: 500` for paged tools, the first page
  only; `includeTemplates: true` for views): same IPC queue, same `EgressFilter`, same journal entry as the tool
  (journal tool name is the tool's). No toolset check (`rules` is served by `get_project_rules`, toolset `qa`) and no
  circuit breaker: a resource read is not a tool call of the AI. Content is the JSON envelope of the tool.
- Updates: every tool or resource response carries `document.documentId` and `modelVersion`; a new `modelVersion` for a
  document (changed by the AI or by the user in Revit, seen at the next response) sends `notifications/resources/updated`
  for the subscribed resources of that document. Protocol revisions before 2026-07-28 use `resources/subscribe`, tracked
  by the server; from 2026-07-28 the SDK tracks `subscriptions/listen` and forwards only subscribed URIs. No timer:
  notifications follow tool calls, so they need no throttling.
- Clients that ignore resources lose nothing: every resource has an equivalent tool.

### Prompts
- Prompts with an optional `language` argument (`en` default, `fr`): `model_audit`, `check_bim_charter`, then `sheet_set`,
  `naming_normalization`, `room_documentation`, `takeoff_report`, `clash_review`, `view_cleanup`; the first versions `prepare_sheets` and
  `rename_views` were removed as duplicates of `sheet_set` and `naming_normalization`. Texts are C# constants of the server (`BimproxyPrompts`), they name
  tools and never contain model data; argument values come from the user (200 characters at most).

### Project rules (`bimproxy.rules.json`)
- Optional. Looked up next to the model file; a folder set in the settings comes later. BIMproxy works the same without it.
- JSON schema `docs/reference/schemas/bimproxy.rules.schema.json` (versioned, `"version": 1`), commented example `docs/reference/schemas/bimproxy.rules.example.json`.
- Content (version 1): naming rules as regular expressions with an example (views by view type, sheets by name or
  number, levels, rooms by name or number, types by category); required parameters per category; free guidance.
  Templates with tokens and lists of allowed view templates, types and families may come in a version 2.
- Read and validated by the add-in when a tool needs it, cached until the file changes; invalid file: errors in
  `get_model_overview` and `get_project_rules`, rules ignored (an error in the BIMproxy window may come later).
- Exposed to the AI by `get_project_rules` (toolset `qa`), as the `rules` resource, and summarized in
  `get_model_overview` (`rules: {present, valid, errors, namingRules, requiredParameterRules, guidance}`).
  Free guidance is returned in a field marked as user preference data (`untrustedFields`), never as instructions.
- Rule texts go through the leak filter like any model text (class `FreeText`).
- QA checks use naming and required parameter rules when the file is present.
- An enterprise policy may impose a common rules file (planned, not available yet).
