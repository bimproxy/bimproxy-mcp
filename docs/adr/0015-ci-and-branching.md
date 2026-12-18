# ADR 0015: CI, branching and generated documentation

Status: accepted (2026-11-26)

## Decision
- **GitHub Flow** (maintainer decision): `main` always stable; one short branch per change; merge into
  `main` only after a maintainer review; a SemVer tag per published version. No `dev` branch.
- **Economical CI** (Windows minutes count double):
  - integration branches and pull requests: build Debug.R27, whitespace check, unit tests (work branches are
    checked locally before they merge, so they do not use CI minutes);
  - `main` and manual runs: build of the four Revit configurations in Release, tests, generated-docs check,
    vulnerable package check (NuGet audit makes the build fail on known vulnerabilities).
  - Git LFS objects are not downloaded in CI (models are only used by local integration tests).
- **CodeQL** requires GitHub Code Security on private repositories (paid): the workflow is present but runs only when
  the repository is public. Dependabot (NuGet and Actions, weekly, grouped, 7-day cooldown, the Revit API packages in
  their own group) is free and enabled.
- **Supply chain**: every GitHub Action is pinned by full commit SHA with the version in a comment.
- **Generated docs**: `docs/reference/tools/` comes from `BIMproxy.Server --print-tools-markdown`; a unit test fails when the
  committed file differs, so CI fails too.
- **Signing**: 0.1.0, 0.2.0 and 0.3.0 are not code-signed. From the next release on, releases are built by
  `.github/workflows/release.yml` on a tag `vX.Y.Z`, in the public repository only, and signed through SignPath (free
  for open source, certificate by SignPath Foundation): BIMproxy's own binaries, the setup scripts and the uninstaller
  first, then the setup. Each request is approved by hand; the result is a draft GitHub Release. Windows 11 Smart App
  Control blocks unsigned programs with no way to run them anyway, so signing is required, not optional. Policy:
  [docs/security/code-signing.md](../security/code-signing.md).
- **Release rehearsal**: `.github/workflows/release-rehearsal.yml` plays the same signed release with a throwaway test
  certificate (same SignPath include patterns, then a signed test setup installed and uninstalled in a test folder).
  It runs only when the packaging or signing files change, and by hand. Third-party libraries are not signed by us:
  their authors' files are shipped as published, and Smart App Control lets them load (checked on Windows 11 with
  Smart App Control on, December 2026).
