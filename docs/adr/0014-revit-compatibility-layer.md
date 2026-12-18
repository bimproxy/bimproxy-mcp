# ADR 0014: Revit compatibility layer

Status: accepted (2026-11-26)

## Decision
- Version differences are isolated in `src/BIMproxy.Revit/Compatibility/` behind static methods or interfaces.
  `REVIT20xx` and `REVIT20xx_OR_GREATER` symbols (defined by `src/build/Revit.props`) may appear **only** there
  (enforced by `RepositoryRulesTests`). The loader and `Transport/Security/PlatformPipes.cs` use `NETFRAMEWORK`
  for runtime differences, not Revit differences.
- Contracts are identical for every version (64-bit ids).

## Differences handled (one test per difference when Revit-dependent)
| Difference | Since | Handling |
|---|---|---|
| `ElementId.Value` (64-bit) | 2024 | `RevitElements.ToInt64`: no conditional code needed with 2024 as minimum |
| `Document.CreationGUID` | 2024 | used directly for document ids |

To be completed by every change that meets a new difference.
