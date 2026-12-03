# Contributing to BIMproxy

Thank you for your interest. The architecture is described in [docs/architecture.md](docs/architecture.md) and the
decisions in [docs/adr](docs/adr).

## Developer Certificate of Origin (DCO)

Contributions are accepted under the [Developer Certificate of Origin 1.1](https://developercertificate.org/): by
adding a `Signed-off-by` line to each commit you certify that you wrote the change, or otherwise have the right to
submit it, under the project licence. There is nothing to sign beforehand. Add the line with `git commit -s`:

```
Signed-off-by: Your Name <you@example.com>
```

Your contribution is licensed under Apache-2.0, like the rest of the project (inbound = outbound, section 5 of the
licence). You keep the copyright on it. A pull request whose commits are not all signed off cannot be merged.

## Ground rules
- English for code, comments, commits and technical documentation.
- [Conventional Commits](https://www.conventionalcommits.org/) (`feat:`, `fix:`, `docs:`, `test:`, `refactor:`, `chore:`).
- GitHub Flow: branch from `main`, open a pull request, a maintainer reviews and merges. `main` is always stable.
- Follow [docs/conventions.md](docs/conventions.md). Warnings are errors.
- Never invent Revit API members: check the official Revit API documentation for every version you touch.
- Never attach or commit customer models. A test model never contains real names, paths or client data.
- New dependencies must have a licence compatible with Apache-2.0 and enterprise use, and need maintainer approval.
- Code taken from another project is accepted only if its licence allows it and it is fully rewritten to BIMproxy's
  architecture; say where it comes from in the pull request (the maintainer lists it in [NOTICE](NOTICE)).
- Every source file we own starts with the two header lines
  `Copyright 2026 The BIMproxy Authors` and `SPDX-License-Identifier: Apache-2.0` (in the comment syntax of the
  language). A test fails when a file lacks them.

## Build and test

Requirements: Windows 10 or 11, the .NET SDK 10 (see `global.json`) and PowerShell. Revit 2027 is needed only for the
integration tests.

```powershell
.\scripts\build.ps1             # Debug build for Revit 2027, plus the formatting check
.\scripts\build.ps1 -Revit all  # Revit 2024 to 2027 (warnings are errors)
.\scripts\test.ps1              # unit and protocol tests, no Revit needed
```

Never run a full `dotnet format` on the solution: the build script checks whitespace only.

### Test models and Revit integration tests

The integration tests (`.\scripts\test.ps1 -Integration`) run inside Revit 2027 on copies of the test models in
`tests/models`, named `BIMproxy-Test-*`. The models are stored with [Git LFS](https://git-lfs.com/): install it
(`git lfs install`) before you clone, or run `git lfs pull` afterwards. If you prefer not to download them, regenerate
them from the default Autodesk project template with `.\scripts\generate-test-models.ps1` (Revit 2027 must run with
the deployed Debug add-in: `.\scripts\deploy.ps1`, then `.\scripts\start-revit.ps1 -NoModel`). The models contain no
customer data. Pull requests that do not touch Revit code do not need Revit.

## Adding a tool
1. Descriptor and DTOs in `src/BIMproxy.Contracts/Tools/<Area>/` (see `Levels/ListLevels.cs`), registered in
   `ToolCatalog` and `ContractsJsonContext`.
2. Handler in `src/BIMproxy.Revit/Commands/<Area>/` (see `Levels/ListLevelsHandler.cs`), registered in `BimproxyApplication`.
3. Tests, then `.\scripts\generate-docs.ps1`.

## Licence of your contribution
Your contribution is distributed under the [Apache License 2.0](LICENSE), like the rest of the project. The name
"BIMproxy" is covered by [TRADEMARKS.md](TRADEMARKS.md). To be listed as one of "The BIMproxy Authors", add your name
or pseudonym to [AUTHORS](AUTHORS) in your pull request.
