# Adding a tool

1. Descriptor and DTOs in `src/BIMproxy.Contracts/Tools/<Area>/` (see `Levels/ListLevels.cs`), registered in `ToolCatalog`
   and `ContractsJsonContext`.
2. Handler in `src/BIMproxy.Revit/Commands/<Area>/` (see `Levels/ListLevelsHandler.cs`), registered in `BimproxyApplication`.
3. Tests, then `.\scripts\generate-docs.ps1`.

Conventions for arguments, units and write tools: [conventions.md](conventions.md) and
[ADR 0025](../adr/0025-full-coverage-conventions.md).
