# Contributing to BIMproxy

Thank you for your interest. Read the [architecture](../docs/contributing/architecture.md), the
[conventions](../docs/contributing/conventions.md) and the [decisions](../docs/adr) first.

## Developer Certificate of Origin (DCO)

Contributions are accepted under the [Developer Certificate of Origin 1.1](https://developercertificate.org/). Add a
`Signed-off-by` line to each commit with `git commit -s`: it certifies that you wrote the change, or have the right to
submit it, under the project licence. There is nothing to sign beforehand.

```
Signed-off-by: Your Name <you@example.com>
```

Your contribution is licensed under Apache-2.0 ([LICENSE](../LICENSE)) and you keep the copyright. A pull request whose
commits are not all signed off cannot be merged.

## Ground rules

- English for code, comments, commits and technical documentation. [Conventional Commits](https://www.conventionalcommits.org/).
- Branch from `main` and open a pull request. Warnings are errors. Never invent Revit API members: check the Revit API
  documentation for every version you touch (2024 to 2027).
- Never attach or commit customer models. New dependencies need maintainer approval and a licence compatible with Apache-2.0.
  Code taken from another project is accepted only if its licence allows it and it is fully rewritten; say where it comes
  from in the pull request.
- Every source file starts with `Copyright 2026 The BIMproxy Authors` and `SPDX-License-Identifier: Apache-2.0`.

## Build and test

Requirements: Windows 10 or 11, the .NET SDK 10 (see `global.json`) and PowerShell. Revit 2027 is needed only for the
integration tests.

```powershell
.\scripts\build.ps1             # Debug build for Revit 2027, plus the formatting check
.\scripts\build.ps1 -Revit all  # Revit 2024 to 2027
.\scripts\test.ps1              # unit and protocol tests, no Revit needed
.\scripts\generate-docs.ps1     # after a tool descriptor changes
```

Never run a full `dotnet format` on the solution. More: [testing](../docs/contributing/testing.md),
[adding a tool](../docs/contributing/adding-a-tool.md), [trademarks](../docs/trademarks.md), [security](SECURITY.md).
