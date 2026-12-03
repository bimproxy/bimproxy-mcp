# ADR 0010: Dependency isolation inside Revit

Status: accepted (2026-11-26). Verified in Revit 2027.4.

## Context
Revit 2027 ships its own `Microsoft.Extensions.Logging.Abstractions` 8.0, `Microsoft.Extensions.Primitives` 8.0 and
`Newtonsoft.Json`; other add-ins ship their own versions of common libraries (SQLite, JSON, logging). In a single load context the first version loaded wins and the others fail.
Revit 2026 introduced a native isolation option that community reports describe as not working reliably.

## Decision
- The `.addin` manifest points to **`BIMproxy.Revit.Loader`**, a tiny assembly that depends only on the Revit API.
- On .NET (Revit 2025+) it creates an `AssemblyLoadContext` named "BIMproxy" backed by an `AssemblyDependencyResolver`
  on `BIMproxy.Revit.deps.json`: BIMproxy's dependencies (and native libraries) load from the add-in folder; the Revit API,
  absent from the deps file, resolves to Revit's copy in the default context.
- Ribbon commands are instantiated by Revit in the default context, so the only ribbon command (`ShowPaneCommand`)
  lives in the loader and needs nothing but the Revit API and the pane id.
- Revit 2024 (.NET Framework) has no load contexts: the add-in loads normally; dependencies there are kept minimal.
- The loader never throws into Revit: failures are written to `%LOCALAPPDATA%\BIMproxy\logs\loader.log`.

## Consequences
Verified in Revit 2027: BIMproxy loads with its Microsoft.Extensions 10.x next to Revit's 8.0 copies.
