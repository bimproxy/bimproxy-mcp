# BIMproxy documentation

[Version française](fr/README.md)

## Use BIMproxy
- [Install](install.md): the setup, one command, or an AI agent; update and uninstall.
- [Connect your assistant](clients.md): Claude, Codex, VS Code, Cursor, Gemini CLI and the others.
- [What the AI sees](data-transparency.md): what leaves Revit, what never does, and how to check.
- [Folders the AI may use](files-and-folders.md): the folders you allow, and how exports write there.
- [Limits](limits.md): what BIMproxy does not do, and the risks that remain.
- [Practice guide](practice-guide.md): for BIM managers and IT, rules files and deployment.
- [The bench](bench.md): how BIMproxy is measured, and how to repeat it.

## Reference
- [Tools](reference/tools/README.md): every tool, by toolset (generated).
- [Data by tool](reference/data-by-tool.md): what each tool can send to the AI (generated).
- [Revit coverage](reference/revit-coverage.md): what the Revit API allows and what BIMproxy covers.
- [Project rules schema](reference/schemas/README.md): `bimproxy.rules.json`, its schema and a commented example.

## Security
- [Security policy](../.github/SECURITY.md): how to report a vulnerability.
- [Threat model](security/threat-model.md): assets, threats and mitigations.
- [Code signing](security/code-signing.md): what is signed and how a release is made.

## Contribute
- [Contributing](../.github/CONTRIBUTING.md): sign-off, ground rules, build and test.
- [Architecture](contributing/architecture.md), [conventions](contributing/conventions.md),
  [testing](contributing/testing.md), [adding a tool](contributing/adding-a-tool.md).
- [UI design](contributing/ui-design.md) and [write failures](contributing/write-failures.md).
- [Decisions (ADRs)](adr/README.md).

## Next
- Test Revit 2024, 2025 and 2026 and the other assistants in real conditions.
- Code signing of the add-in and the installer.
- The last parts of the Revit coverage: loads on analytical members, DGN links, spot dimension types, legends.

Licence: Apache-2.0. The name BIMproxy is covered by the [trademark policy](trademarks.md).
