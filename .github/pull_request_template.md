## What this changes
<!-- One or two sentences. Link the issue it fixes, if any. -->

## Checklist
- [ ] The change is focused: one topic per pull request
- [ ] `.\scripts\build.ps1` (and `-Revit all` if Revit code changed): zero warnings
- [ ] `.\scripts\test.ps1` green; new tests for new behaviour
- [ ] Integration tests in Revit 2027 if Revit code changed (`.\scripts\test.ps1 -Integration`)
- [ ] Risk level and MCP annotations exact; model text declared in `untrustedFields`
- [ ] `docs/reference/tools/` regenerated if a tool changed (`.\scripts\generate-docs.ps1`)
- [ ] No new dependency, no network call (only the opt-in update notice, ADR 0029), no model data in logs
- [ ] Every commit is signed off (`git commit -s`, Developer Certificate of Origin, see CONTRIBUTING.md)
