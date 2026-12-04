# Changelog

All notable changes are documented here. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versioning: [SemVer](https://semver.org/). The tool reference is in [docs/tools.md](docs/tools.md).

## [Unreleased]

## [0.2.0] - 2026-12-04

### Added
- Update notice, off unless you turn it on (setup box or BIMproxy settings): once a day the Revit add-in asks GitHub
  for the number of the latest version and the BIMproxy menu says when a new one is out. Nothing else is sent, nothing
  is downloaded. IT can turn it off with the policy value `UpdateNotice` = 0 (ADR 0029).
- The AI checks its modelling before it answers: it always reads back what it made and runs `qa_check` with
  `last_write`, and cuts one temporary section with `create_section` when the vertical matters (levels, floors, roofs,
  stairs, wall tops and bases, openings, structure between levels). Nothing is left in the model.

### Changed
- The setup and uninstaller logo is the brand blue in the light and the dark mode.
- On a French Windows, the confirmation BIMproxy shows in Claude before a large change is in French.

### Fixed
- Opening the uninstaller directly (unins000.exe) no longer asks "Are you sure...?" after everything was removed.

## [0.1.0] - 2026-12-03

First public release. Free, not code-signed yet. Revit 2027 is tested in Revit; Revit 2024, 2025 and 2026 are built but
not tested in Revit yet.

### Added
- 153 tools for Revit: elements, families and types, parameters, materials, views and sheets, schedules, rooms and
  areas, MEP, structure, annotation, exports, coordination, analysis, documents and workflows. Only 26 core tools are
  listed to the AI; the others are found on demand, which keeps the tool list small.
- Anonymization on by default: names of people, projects, clients, files and addresses become stable aliases, free
  text is masked, view captures are masked and checked by a local offline OCR. The window shows what the AI sees.
- Safe changes: risk levels, confirmations for large or irreversible changes, dry run, atomic batches, idempotency
  keys, one-click undo, and a tamper-evident local audit journal.
- Expert mode, off by default and turned on only by the user in the settings: free C# scripts (shown for approval,
  one undo entry) and answers to Revit dialogs with the user's rules.
- Revit UI: a menu under the BIMproxy ribbon button, a floating activity pill and approval cards at the top-right of
  the view, a window with activity, history and settings, in English and French, light and dark.
- Secure local transport between the server and Revit: per-user named pipe with ACL and session token. No telemetry
  and no outbound network.
- Install: per-user `setup.exe` (English and French, light and dark), zip with `install.ps1` and `uninstall.ps1`, and an
  install prompt for Claude Code. Revit 2024, 2025, 2026 and 2027 are supported by the package.
- Apache-2.0 licence, notices of third-party components, and MCP resources and prompts for common tasks.

[Unreleased]: https://github.com/bimproxy/bimproxy-mcp/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/bimproxy/bimproxy-mcp/releases/tag/v0.1.0
