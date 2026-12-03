# ADR 0002: Revit API references

Status: accepted (2026-11-26)

## Context
CI runners have no Revit. Autodesk does not publish the API assemblies on NuGet.

## Decision
Reference `Nice3point.Revit.Api.RevitAPI` and `Nice3point.Revit.Api.RevitAPIUI` (MIT, widely used), one version per
Revit year selected by the build configuration in `Directory.Packages.props`, with `ExcludeAssets="runtime"` and
`PrivateAssets="all"`: they are compile-time references only, never copied, never redistributed. Revit loads its own DLLs.
The packages also ship `RevitAPI.xml`, the documentation used to verify every API member (`<since>` tags).

## Alternatives rejected
- Referencing the local Revit installation: impossible in CI, ties the build to one machine.
- Committing Autodesk DLLs: redistribution not allowed.

## Consequences
Version bumps of the reference packages are Dependabot updates reviewed like any dependency.
