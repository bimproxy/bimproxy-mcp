# ADR 0001: Target frameworks and supported Revit versions

Status: accepted (2026-11-26)

## Context
The first plan targeted Revit 2022-2027 and a .NET 8 MCP server. Facts checked on 2026-11-26:
- Revit 2027.4 runs on **.NET 10** (`*.runtimeconfig.json` in the Revit folder: `tfm net10.0`; the 2027 reference
  package ships `ref/net10.0-windows7.0`).
- .NET 8 support ended in November 2026; .NET 10 is the current LTS.
- Autodesk supports the current release and the three previous ones: 2024-2027. `ElementId.Value` (64-bit) exists
  since 2024, which removes the largest API difference.

## Decision (approved by the maintainer)
- Supported Revit versions: **2024, 2025, 2026, 2027**.
- Add-in: R24 `net48`, R25/R26 `net8.0-windows`, R27 `net10.0-windows` (dictated by Revit).
- Server, tests and tools: `net10.0-windows`.
- Contracts and Core: `netstandard2.0` (loadable by every add-in). Transport: `net48;net8.0-windows` (ADR 0004).
- One build configuration per Revit year: `Debug.R24` ... `Release.R27` (`Directory.Build.props`, `src/build/Revit.props`).
- Test framework: xUnit v3 + AwesomeAssertions (Apache-2.0). FluentAssertions 8+ is **not** used: commercial licence.

## Consequences
- Revit 2025/2026 add-ins run on an out-of-support .NET 8 runtime, imposed by Autodesk; nothing to do on our side.
- Only Revit 2027 is tested in real conditions; 2024-2026 are verified by compilation in CI.
