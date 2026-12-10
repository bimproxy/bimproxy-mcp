# ADR 0022: Optional tools reachable in one conversation (gateway)

Status: accepted.

## Context
The extended toolsets add about 40 tools. The core list holds 44 tools and its budget is 50 (ADR 0020). The
goal is fewer than 30 tools exposed at once, with optional toolsets enabled on demand. But Claude Desktop and
Claude Code ignore `notifications/tools/list_changed` within a conversation (ADR 0019 amendment): a tool enabled with
`enable_toolset` never becomes callable in that conversation.

## Decision
Three core tools give access to every tool of an optional toolset from the first message, whatever the client:
- **`describe_tool`** (`read`, server side): `{tool}` returns its toolset, risk, annotations, full description and
  input JSON schema, exactly as `tools/list` would. The AI calls it once per tool before using it.
- **`run_tool`** (`read`, read-only annotation): `{tool, arguments}` runs a `read` tool of an optional
  toolset (a `view` tool writes files or changes the user's view: see the amendment).
- **`run_write_tool`** (`write`, destructive annotation): `{tool, arguments}` runs a `write`, `destructive` or `view`
  tool of an optional toolset.

Rules:
- The gateway is **unwrapped first** in `ToolCallBridge`: the inner call then goes through exactly the same path as a
  direct call (anti-loop on the inner tool name and arguments, idempotency, confirmations and elicitation, approval
  mode, progress, leak filter, audit journal and history under the inner tool name). Nothing is added inside Revit.
- `run_tool` refuses write and view tools and `run_write_tool` refuses read tools (`invalid_arguments`, hint naming the right
  gateway), so the client's read/write permission prompts stay meaningful.
- Core tools are refused through the gateway (hint: call it directly). `script` tools are never reachable through the
  gateway (their exposure is decided in ADR 0027).
- Optional toolsets are never "enabled": a tool of an optional toolset is callable through the gateway only, and a
  direct call by name answers `tool_not_found` with the exact gateway call (amendment 2026-12-01: the
  `enable_toolset` and `disable_toolset` tools no longer exist).
- `describe_capabilities` lists every optional tool with its title and risk, and says to use `describe_tool` and the
  gateway. The server instructions say the same in one sentence.
- `execute_batch` steps may name optional write tools directly (the batch already runs in Revit by tool name).

## Consequences
- Core grows by 3 tools (47 of 50). New tools go to optional toolsets and do not count in the budget.
- The client may ask the user once for `run_write_tool` and then allow every optional write. BIMproxy's own
  protections do not depend on the client: thresholds, confirmations, approval mode, history and undo.
- One extra call (`describe_tool`) the first time the AI uses an optional tool in a conversation.

## Rejected options
- **Remembered toolsets** (enabled once, exposed from the next conversation): the first request fails and the user
  must open a new conversation; confusing.
- **Everything in core**: about 90 tools, too much context on every request and over the target of fewer than 30 tools.
- **One gateway for reads and writes**: the client could not tell reads from writes and would prompt for every read.

## Amendment: read-only gateway and bound cursors (2026-11-30, foundation audit)
- `run_tool` is a **pure read** gateway: it keeps the read-only and idempotent annotations and accepts `read` tools
  only. `view` tools of optional toolsets write files or change what the user sees (`export`, `show_elements`): they
  go through `run_write_tool` (`describe_tool` says so in `callWith`). A client that lets every `run_tool` call pass
  without asking therefore never lets a file be written without the write prompt.
- `describe_capabilities` no longer lists the annotations of every tool (they come from `describe_tool`), takes an
  optional `toolset`, and went from about 26 000 to about 13 400 characters (a test asserts the budget).
- **Cursors are bound to the call.** The add-in's opaque `nextCursor` is wrapped by the server into a short token
  (`c1.` + base64url of a 6-byte HMAC and the inner cursor). The HMAC covers the tool name, the target document
  (`documentId`, or the active document of the session) and a hash of every other argument except `limit`. A cursor
  used with another tool, another document, other filters, a forged or foreign value, or after a server restart (the key
  is random per process) is refused with `invalid_arguments` before reaching Revit; the hint says to restart paging.
  The model version is not part of the binding: paging a list that changed between pages is tolerated, as before.

## Amendment: tool list diet (2026-12-01)
- `tools/list` exposed 49 tools and 101 632 characters (about 25 000 tokens) with every
  conversation, against the target of fewer than 30 tools.
- **Core is reduced to 26 tools**: `get_model_overview`, the four gateway tools (`describe_capabilities`,
  `describe_tool`, `run_tool`, `run_write_tool`), `list_documents`, `get_document_info`, `query_elements`,
  `get_element`, `get_parameters`, `list_categories`, `list_types`, `list_families`, `list_levels`, `list_views`,
  `get_selection`, `set_selection`, `capture_view`, `capture_elements`, `set_parameters`, `delete_elements`,
  `undo_action`, `execute_batch`, `create_level`, `create_wall`, `place_hosted_instance`. The other former core tools
  moved to optional toolsets (documents, analysis, elements, sheets, architecture, coordination, views). Tool names,
  risks, annotations and input fields did not change.
- **`enable_toolset` and `disable_toolset` are removed.** The gateway is the single road to optional tools; two roads
  confused the AI and cost 2 200 characters. A direct call to an optional tool answers `tool_not_found` with a hint
  naming the exact gateway call (`run_tool` or `run_write_tool`, chosen from the risk of the tool).
  `tools.listChanged` is no longer announced. `describe_capabilities` no longer returns `exposedToolCount` or the
  per-toolset `enabled` flag (they only made sense with enabling).
- **Budget tests never regress** (`EndToEndTests`): at most 26 core tools, `tools/list` at most 40 000 characters,
  each tool at most 3 000 characters, and every optional tool is reachable (`describe_tool` returns its schema and the
  right `callWith`). The shared parameter texts (`documentId`, `cursor`, `limit`, `dryRun`, `modelVersion`,
  `idempotencyKey`, `confirm`) are one short sentence defined once in `RequestBases.cs`.
- `execute_batch` accepts any tool of any toolset, optional write tools included (unit-tested).
- **Fewer calls**: `describe_tool` also takes `tools` (1 to 10 names, one call, `data` is an array; one unknown name fails the call with `tool_not_found`), and `describe_capabilities` with a `toolset` adds a one-sentence `summary` per tool (the full list stays without). An error raised before the document is resolved still masks every detail, except a technical JSON path of the request (`$.modelVersion`).

## Amendment: short schemas in `tools/list`, full schemas in `describe_tool` (2026-12-07, decision D-6)
- The input schemas were about 24 000 of the 40 000 characters of `tools/list`. A new contract attribute,
  `DescribeOnly`, marks an optional argument of a core tool as accepted and documented but not listed. `tools/list`
  shows the **listed** schema (those arguments left out); `describe_tool` returns the **full** schema, for core and
  optional tools alike. The server accepts every argument exactly as before and still refuses an unknown one.
- The root of a listed schema has no `additionalProperties: false` when at least one argument is left out, so a client
  that validates against it can still send that argument. Nested objects stay closed. A core tool with no omitted
  argument keeps a closed root. The description of a tool with omitted arguments ends with `More arguments: describe_tool.`,
  and the server instructions gain one sentence saying that core tools list their common arguments.
- Never omitted: a required argument, `confirm`, `dryRun`, `modelVersion`, `limit`, `cursor`, and any argument named in the
  server instructions, a prompt or resource text, another core tool description, or the checks of `evals/tasks`
  (a test fails if the attribute is put on a required argument).
- Lossless savings: `["x", "null"]` is no longer written on optional arguments (the argument is simply left out; the server
  still accepts an explicit null), and argument texts no longer repeat `Required.` or the bounds the schema already carries.
- Measured size of `tools/list` (budget-test measure): 39 989 characters before, 35 743 after (-10.6 %). The budget test is
  lowered to 36 000 for the list, 2 900 per tool and 1 900 for `query_elements`.
- Gate (decision D-6), reduced to save quota: smoke level, eager tool loading, 1 pass, before and after the lot. Success 4/5 before, 5/5 after;
  first-turn input tokens 21 862-21 942 before, 20 049-20 134 after, lower on every task (about -8 %). Verdict: kept. A full 49-task run was not made,
  and with one pass per side the total input tokens per task (higher after on two tasks) are run variance that this sample cannot separate from an effect.
