# ADR 0012: Toolsets on demand

Status: accepted (2026-11-27). Implemented.

## Decision
- Every descriptor belongs to a toolset (`Toolsets`): `core` (always exposed) and optional toolsets (`views`, `sheets`,
  `schedules`, `architecture`, `structure`, `mep`, `annotation`, `qa`, `script`), each with a stable lowercase name and
  one-line description.
- Server-side tools declare `ExecutesInServer = true` on `ToolDescriptor`. They run inside `BIMproxy.Server` without IPC
  to Revit, and still build every response through `EgressFilter.ForServer()` with `document: null` and the standard
  `ToolResponse<T>` envelope.
- Superseded by ADR 0022 (amendment 2026-12-01): there are no enabling tools. `tools/list` returns the `core`
  toolset only (26 tools when decided, 27 since `read_chain`, ADR 0030; no `tools.listChanged`); every other toolset is reached through `describe_tool`, `run_tool`
  and `run_write_tool`. A direct call to an optional tool fails without IPC with `tool_not_found` and a hint naming
  the exact gateway call. The add-in still validates that a called tool exists (defence in depth).
- `describe_capabilities` (risk `Read`, in `core`) returns every toolset (including planned toolsets with `toolCount: 0`,
  which can be enabled as a no-op so the AI learns the roadmap), its tools (`name`, `title`, `risk`, `annotations`), and
  the effective permission state (`script: "disabled"` until settings/permissions arrive in a later release).

## Implementation
- Contracts: `src/BIMproxy.Contracts/Tools/ToolDescriptor.cs` (`ExecutesInServer`), `src/BIMproxy.Contracts/Tools/Toolsets.cs`
  (`ToolsetDefinition`, `AllowedStringValuesAttribute`, `Toolsets.All`), `src/BIMproxy.Contracts/Tools/Meta/`
  (`DescribeCapabilities.cs`), `ToolCatalog.cs`, `ContractsJsonContext.cs`.
- Server: `src/BIMproxy.Server/Tools/ToolsetSessionState.cs` (`ToolsetSessionState`, `SessionToolsetRegistry`),
  `McpToolCatalog.cs`, `ServerToolExecutor.cs`, `ToolCallBridge.cs`, `ToolSchemaBuilder.cs`, `BimproxyMcpServer.cs`,
  `Program.cs`, `ServerInstructions.cs`.
- Tests: `tests/BIMproxy.Server.Tests/ToolsetTests.cs`, `EndToEndTests.cs`, `CatalogAndDocsTests.cs`.

Note (2026-12-01): `enable_toolset`, `disable_toolset`, the per-session enabled set and the
`notifications/tools/list_changed` notification were removed; core was 26 tools (27 since ADR 0030) and every other toolset is reached through
the gateway (ADR 0022 amendment "tool list diet"). The rest of this ADR describes the original design.
