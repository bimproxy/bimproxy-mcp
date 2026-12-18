# ADR 0003: Solution architecture and dependency rules

Status: accepted (2026-11-26)

## Decision
Two processes: the MCP server (stdio, restartable at will) and the host add-in inside Revit. The server is a thin
translator: it lists tools from the catalog and forwards calls; **all tool logic, the audit journal and the exact
MCP content are produced by the add-in** and passed through unchanged, so what the journal records is exactly what
the AI received.

Projects and allowed references: see the project table of `docs/contributing/architecture.md`. Enforced by `RepositoryRulesTests`.

Cross-host abstractions (future `BIMproxy.AutoCAD`): Contracts (catalog, envelopes, IPC), Core (limits, untrusted text,
paging, audit, activity), Transport (pipe host and client) and Server (catalog-driven bridge, session discovery with
`hostKind`) contain nothing Revit-specific. An AutoCAD host would add its own project implementing the same IPC
methods. No speculative interface was added for it.

DI with `Microsoft.Extensions.DependencyInjection` in the server and in the add-in (composition root:
`BimproxyApplication`). `ValidateOnBuild` is on.

## Consequences
- Restarting the server never touches Revit; add-in changes need a Revit restart (locked DLLs).
- A tool = descriptor (Contracts) + handler (host). The server needs no change to expose a new tool.
