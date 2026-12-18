# Architecture

## Overview

```
 MCP client (Claude, any MCP client)
      |  stdio, MCP (JSON-RPC)
      v
 BIMproxy.Server (.NET 10)                      tool catalog -> tools/list (strict schemas, exact annotations)
      |  bimproxy/tools/call                    discovery: %LOCALAPPDATA%\BIMproxy\sessions\*.json (user-only ACL)
      |  named pipe "BIMproxy-{pid}-{random}"   ACL: current user only, NETWORK denied; 256-bit token; protocol version
      v
 Revit process
   BIMproxy.Revit.Loader  --(AssemblyLoadContext "BIMproxy", Revit 2025+)-->  BIMproxy.Revit
                                                                           |  IpcRequestHandler
                                                                           |  ToolDispatcher -- audit journal (hash chain)
                                                                           |       |          -- activity feed --> BIMproxy.Revit.UI (top-right menu, pill and approvals)
                                                                           |  RevitExecutor (single ExternalEvent, main thread, timeouts)
                                                                           |  IRevitToolHandler (one per tool) -> ToolResponse envelope
```

## A call, step by step (`list_levels`)
1. The MCP client calls `tools/call list_levels {"limit":10}`.
2. `ToolCallBridge` (server) checks the tool exists, assigns a call id, applies the 120 s deadline and forwards
   `bimproxy/tools/call` through `RevitGateway`, which discovered the Revit session file and authenticated with its token.
3. `ToolDispatcher` (add-in) publishes "received/queued", enqueues the work on `RevitExecutor`.
4. On Revit's main thread `ListLevelsHandler` parses the strict arguments, resolves the document, validates the page,
   collects levels with a quick filter, projects the page, wraps names as `ModelText`, builds the envelope with the
   model version token and units.
5. The egress filter renders the envelope: identity, person, location and file values become stable aliases, known
   sensitive values are replaced everywhere, failures are masked.
6. The dispatcher journals the exact arguments and the exact JSON returned, publishes "completed", returns the result.
7. The server passes the content through unchanged to the MCP client.

## Key decisions
See the decision records in [adr/](../adr): target frameworks, Revit references, IPC, execution queue, tool contracts,
permissions, undo, audit journal, toolsets, anonymization and single egress point, and the later ones.

## Files created on the user's machine
`BIMPROXY_DATA_DIR` moves the data folder `%LOCALAPPDATA%\BIMproxy`: every file the add-in and the server write (tests,
side-by-side runs; both processes must see the same value). Installed and development server builds stay in place.
`BIMPROXY_SETTINGS_PATH`, `BIMPROXY_SESSIONS_DIR` and `BIMPROXY_LOG_DIR` (server) move one item and win over it. The
migration of the former data folder runs only when it is unset.

| Path | Content | Created by |
|---|---|---|
| `%APPDATA%\Autodesk\Revit\Addins\2027\BIMproxy.addin`, `...\BIMproxy\` | add-in (development deployment) | `scripts/deploy.ps1` |
| `%LOCALAPPDATA%\BIMproxy\sessions\{id}.json` | pipe name, token, pid (user-only ACL), deleted on Revit exit | add-in |
| `%LOCALAPPDATA%\BIMproxy\audit\audit.db` | append-only SQLite audit journal (WAL mode, hash chain) | add-in |
| `%LOCALAPPDATA%\BIMproxy\privacy\{creationGuid}.bin` | per-project alias table, DPAPI-encrypted for the Windows user (`.corrupt` kept aside if unreadable) | add-in |
| `%LOCALAPPDATA%\BIMproxy\privacy\dictionary.txt` | optional user dictionary of sensitive terms | user |
| `%LOCALAPPDATA%\BIMproxy\settings.json` | user settings (`privacyLevel`, `openConfirmed`: written by Settings, Privacy), optional | user |
| `%LOCALAPPDATA%\BIMproxy\ui.json` | per-user window preferences (expanded size, position, mode, selected page, notifications) | add-in |
| `%LOCALAPPDATA%\BIMproxy\logs\addin-yyyyMMdd.log`, `loader.log` | technical logs, no model data | add-in |
| `%LOCALAPPDATA%\BIMproxy\logs\server-yyyyMMdd.log` | technical server logs (UTC, daily / 10 MB rolling, 14 files kept, user-only ACL), no model data; `BIMPROXY_LOG_DIR` / `BIMPROXY_LOG_LEVEL` | server |
| `%LOCALAPPDATA%\BIMproxy\dev\server\` | development server build | `scripts/restart-server.ps1` |
