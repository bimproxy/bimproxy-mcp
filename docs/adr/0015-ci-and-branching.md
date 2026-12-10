# ADR 0015: CI, branching and generated documentation

Status: accepted (2026-11-26)

## Decision
- **GitHub Flow** (maintainer decision): `main` always stable; one short branch per change; merge into
  `main` only after a maintainer review; a SemVer tag per published version. No `dev` branch.
- **Economical CI** (Windows minutes count double):
  - integration branches and pull requests: build Debug.R27, whitespace check, unit tests (lot branches are
    checked locally before they merge, so they do not use CI minutes);
  - `main` and manual runs: build of the four Revit configurations in Release, tests, generated-docs check,
    vulnerable package check (NuGet audit makes the build fail on known vulnerabilities).
  - Git LFS objects are not downloaded in CI (models are only used by local integration tests).
- **CodeQL** requires GitHub Code Security on private repositories (paid): the workflow is present but runs only when
  the repository is public. Dependabot (NuGet and Actions, weekly, grouped, 7-day cooldown, the Revit API packages in
  their own group) is free and enabled.
- **Supply chain**: every GitHub Action is pinned by full commit SHA with the version in a comment.
- **Generated docs**: `docs/tools.md` comes from `BIMproxy.Server --print-tools-markdown`; a unit test fails when the
  committed file differs, so CI fails too.
- **Signing**: the installer is not code-signed yet; Authenticode signing is planned for a later release.
