# Roadmap

This is a statement of intent, not a promise of dates. Versioning follows [SemVer](https://semver.org/). Revit support
follows the four most recent Revit versions.

## Released: 0.3.1

0.3.1 is 0.3.0 with a security update of a .NET dependency (see the changelog).

- Reading and changing in fewer steps: `read_chain`, a read part in `execute_batch`, positions given by grids and walls,
  grids and types in the model overview.
- A short check after every write, "N AI changes" with Keep and Undo all, a practice charter, a refusal on elements
  borrowed by another user (unit-tested only).
- Real-world coordinates withheld below the Open level; neutral folder aliases; a last check on every answer.
- Limits page, table of what each tool can send, and a benchmark anyone can repeat.

## Released: 0.2.0

- Update notice, off unless the user turns it on (setup or settings); IT can turn it off by policy.
- The AI checks its modelling before it answers: quality check of the last write and a temporary section.
- French confirmation prompt in Claude on a French Windows; blue logo in the setup; uninstaller fixes.

## Released: 0.1.0

- Reading, vision (masked view captures), writing with risk levels, approvals, dry run, atomic batches and undo.
- 153 tools covering the Revit model, 26 of them always listed and the others in optional toolsets.
- Anonymization by default, a local audit journal, and a window that shows what the AI sees.
- Expert mode (C# scripts and answers to Revit dialogs), off by default.
- Per-user installer and zip, MCP resources and prompts, English and French interface, AI evaluations.
- Revit 2027 tested; Revit 2024, 2025 and 2026 built but not tested in Revit.

## Next

- Test Revit 2024, 2025 and 2026 in real conditions and fix what the tests find.
- Code signing of the add-in and of the installer.
- Updated dependencies (major versions of Microsoft.Extensions and Roslyn).
- Feedback from the first users: usability, missing tools, wrong answers.

## Later

- An MSI package and centralized policies for companies (not available today).
- SBOM and signed releases.
- Diagnostics export and an independent external security review.
