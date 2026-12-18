# ADR 0011: Integration tests in Revit

Status: accepted (2026-11-26)

## Decision
- Integration tests are **black-box tests through the real chain**: an MCP client starts the real `BIMproxy.Server`,
  which talks to the real add-in in a running Revit 2027 (`tests/BIMproxy.Revit.IntegrationTests`, run by
  `scripts/test.ps1 -Integration`). They test what users get, including the transport, the queue and serialization.
- Test models are **generated** from the Autodesk default template by a Debug-only IPC method
  (`bimproxy/dev/generateTestModels`, compiled out of Release builds): `BIMproxy-Test-Levels.rvt` and
  `BIMproxy-Test-Offset.rvt` (project base point 10 m up). They contain no customer data and are generated, not
  distributed (`tests/models/README.md`). Every run works on a copy in `tests/models/.work/`.
- In-process test frameworks (third-party packages) were not adopted for now: they add a dependency and a second
  way to start Revit; black-box tests already cover handlers. Re-evaluate if handler-level tests become necessary.

## Consequences
- Integration tests need Revit 2027 running with the deployed Debug add-in; they are skipped elsewhere (CI).
- First result: the offset model showed that `Level.ProjectElevation` is measured from the internal origin.
