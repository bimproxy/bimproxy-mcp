# BIMproxy

**An MCP server and Revit add-in that give AI assistants such as Claude safe, anonymized access to the Revit model you
have open.** Free and open source (Apache-2.0), Windows only. Website: [bimproxy.com](https://bimproxy.com).

Version 0.3.1. Revit 2027 is tested; Revit 2024, 2025 and 2026 are built but **not tested** in this release
(see [Support](#support)).

## What it does

You ask your AI assistant a question about the model open in Revit ("List the levels of my model", "Which doors have no
fire rating?", "Rename these sheets"). The assistant calls BIMproxy tools to read the model, check it, capture views and,
when you ask for it, change it. BIMproxy runs on your computer next to Revit and talks only to your local MCP client.

- **154 tools, 27 always listed.** Elements, families, parameters, materials, views, sheets, schedules, rooms, MEP,
  structure, annotation, exports, coordination, analysis and documents. The 27 core tools are always visible to the AI;
  the others are found on demand, which keeps its tool list short and cheap. Reference: [docs/tools.md](docs/tools.md).
- **Fewer steps, safer writes.** The AI can read in one call what used to take many (`read_chain`), change the elements it
  found in one batch, and place walls and rooms "on grid B, from grid 2 to grid 4". After every write a short report
  tells what looks wrong, and the Revit window shows "N AI changes" with **Keep** and **Undo all**. A write on an
  element borrowed by another user is refused. See [Limits](docs/limits.md) and the [changelog](CHANGELOG.md).
- **Resources and prompts** for common tasks (model audit, sheet sets, BIM charter checks), in English and French.

## Safety and privacy

- **Anonymized by default.** Names of people, projects, clients, files, addresses and the Windows user are replaced by
  stable aliases (`PROJECT_1`, `PERSON_3`, `FILE_1`) before anything leaves Revit, free text is masked, and view captures
  are masked and checked by an offline OCR. What the AI sees is shown in the BIMproxy window.
  See [docs/data-transparency.md](docs/data-transparency.md).
- **You stay in control of changes.** Every tool has a risk level; large or irreversible changes ask for your approval;
  dry run, atomic batches, one-click undo, and a local tamper-evident audit journal for every write.
- **Local only.** No telemetry, no outbound network at run time. The only output is the answer to your local MCP
  client; what that client does with it is decided by the client. One exception, only if you turn it on (setup or
  settings): once a day the add-in asks GitHub for the number of the latest version, to tell you when a new one is out.
  Nothing else is sent and nothing is downloaded. See [docs/adr/0029-update-notice.md](docs/adr/0029-update-notice.md).
- **Expert mode is off by default.** Free C# scripts and answers to Revit dialogs exist, but only if you turn them on
  in the settings, and each script is shown for your approval unless you choose otherwise.
  See [docs/adr/0027-expert-mode.md](docs/adr/0027-expert-mode.md) and [docs/threat-model.md](docs/threat-model.md).

## Download and install

Download from the [GitHub Releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest) page:

- `bimproxy-0.3.1-setup.exe`: the installer (recommended). Per user, no administrator rights.
- `bimproxy-0.3.1-win-x64.zip`: the same files with `install.ps1` and `uninstall.ps1` for a manual install.
- `SHA256SUMS.txt`: the SHA-256 of both files. Check it before you run anything:
  `Get-FileHash .\bimproxy-0.3.1-setup.exe -Algorithm SHA256`.

**The installer is not code-signed yet.** Windows SmartScreen may warn about an unknown publisher: click
"More info", then "Run anyway", after checking the SHA-256. Windows Smart App Control, if it is on, blocks unsigned
programs: the installer detects it and stops with an explanation before changing anything. Revit also asks once whether
to always load the add-in: click "Always load". Work on a copy of your project.

### Install with your AI assistant

Give your assistant (for example Claude Code) the link to this repository and ask it to install BIMproxy.

**Instructions for the AI assistant.** Tell the user what you will do before you start, then:
1. From the [latest release](https://github.com/bimproxy/bimproxy-mcp/releases/latest), download
   `bimproxy-<version>-win-x64.zip` and `SHA256SUMS.txt` into a new empty temporary folder. Download nothing else.
2. Check that the SHA-256 of the zip is the one in `SHA256SUMS.txt`. If it differs, stop, delete the folder and say so.
3. Extract the zip, read `install.ps1` and summarize what it changes.
4. Ask whether BIMproxy should tell the user when a new version is out (once a day the Revit add-in asks GitHub for the
   number of the latest version; nothing else is sent). Make sure Revit and Claude Desktop are closed, then run
   `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -UpdateNotice on` (or `off`).
5. Show its summary and delete the temporary folder. Never ask for a password or a token. Exit code 4 means it runs
   inside a packaged app: ask the user to run it from a normal Windows PowerShell window.

Step by step, what is changed on your PC, troubleshooting and uninstall: [docs/install.md](docs/install.md)
([en français](docs/install.fr.md)).

### Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by
[SignPath Foundation](https://signpath.org). Signing is requested and in progress: no release is signed yet. Once it is
granted, releases are built on GitHub Actions from this repository and each signing request is approved by a maintainer.
What is signed, team roles and privacy: [docs/code-signing.md](docs/code-signing.md).

## Quick start

1. Install BIMproxy, restart Claude Desktop (or use Claude Code), start Revit and open a model.
2. Ask your assistant: **"List the levels of my model."** The BIMproxy menu and window in Revit show the request.
3. Then try something larger: "Give me an overview of this model", or "Check my sheets for missing titles".

## Support

| | Status |
|---|---|
| Revit 2027 | Built and tested in Revit |
| Revit 2024, 2025, 2026 | Built, **not tested in Revit** in this release |
| Windows | 10 and 11, per-user install, no administrator rights |
| AI clients | Claude Desktop and Claude Code (tested); any MCP client that starts a local stdio server should work |

## How it works

```
MCP client --stdio--> BIMproxy.Server --secure local pipe--> BIMproxy add-in in Revit
```

The add-in executes every request on Revit's main thread through a single queue and returns structured JSON.
Text read from the model (names, comments, parameters) is always returned as data, never as instructions.
Architecture: [docs/architecture.md](docs/architecture.md). Threat model: [docs/threat-model.md](docs/threat-model.md).

## Documentation

- [Install guide](docs/install.md) ([français](docs/install.fr.md))
- [Tool reference](docs/tools.md)
- [What the AI sees](docs/data-transparency.md), [what each tool can send](docs/data-by-tool.md) and [files and folders](docs/files-and-folders.md)
- [Limits](docs/limits.md) ([français](docs/limits.fr.md))
- [Practice guide](docs/practice-guide.md) ([français](docs/guide-cabinet.fr.md))
- [Architecture](docs/architecture.md), [conventions](docs/conventions.md) and [decisions (ADR)](docs/adr)
- [Roadmap](ROADMAP.md) and [changelog](CHANGELOG.md)
- [Code signing policy](docs/code-signing.md)
- [The bench: how BIMproxy is measured, and how to reproduce it](docs/bench.md)

## Contributing

Build and test instructions, the Developer Certificate of Origin (DCO) and the conventions are in
[CONTRIBUTING.md](CONTRIBUTING.md). Security reports go through GitHub private vulnerability reporting:
[SECURITY.md](SECURITY.md).

## Who uses BIMproxy?

Do you use BIMproxy in your practice, your company or your classroom? We would be glad to know it. Add yourself to
the list: [open an issue](https://github.com/bimproxy/bimproxy-mcp/issues/new) with your name or organisation and a
line about how you use BIMproxy, or open a pull request that adds a `USERS.md` entry. Only what you choose to share
is published.

## Licence and trademarks

BIMproxy is released under the [Apache License 2.0](LICENSE). See [NOTICE](NOTICE) and
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) for the notices and [TRADEMARKS.md](TRADEMARKS.md) for the use of the
name "BIMproxy".

Autodesk and Revit are registered trademarks or trademarks of Autodesk, Inc. and/or its subsidiaries and affiliates.
BIMproxy is an independent project, not affiliated with, endorsed or sponsored by Autodesk.
