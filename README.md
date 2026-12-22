# BIMproxy – Autodesk Revit MCP server

<a href="https://bimproxy.com">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/assets/banner.png">
    <img src="docs/assets/banner.webp" width="100%" alt="BIMproxy, the Autodesk Revit MCP server: a building model built step by step by MCP tool calls">
  </picture>
</a>

<p align="center">
  <a href="https://bimproxy.com"><b>Website</b></a> ·
  <a href="https://github.com/bimproxy/bimproxy-mcp/releases/latest"><b>Download</b></a> ·
  <a href="docs/install.md"><b>Install guide</b></a> ·
  <a href="docs/README.md"><b>Documentation</b></a> ·
  <a href="docs/fr/README.md"><b>Français</b></a>
</p>

An MCP server and Revit add-in that give AI assistants such as Claude safe, anonymized access to the Revit model you have
open. Free and open source, Windows only.

Version 0.4.0. Revit 2027 is tested; Revit 2024, 2025 and 2026 are built but not tested in Revit.

## Install

**Windows 11: turn off Smart App Control first** (Windows Security > App & browser control > Smart App Control settings).
It blocks every program that is not code-signed, and BIMproxy is not yet. It is not your antivirus: Microsoft Defender
stays on.

In Windows PowerShell, with Revit closed:

```powershell
irm https://github.com/bimproxy/bimproxy-mcp/releases/latest/download/get.ps1 | iex
```

Or download `bimproxy-0.4.0-setup.exe` or `bimproxy-0.4.0-win-x64.zip` from [Releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest).
Details, SmartScreen, Smart App Control and uninstall: [docs/install.md](docs/install.md).
Releases are not code-signed yet: [code signing policy](docs/security/code-signing.md).

## Quick start

1. Install BIMproxy, restart your assistant, start Revit and open a model.
2. Ask: **"List the levels of my model."** The BIMproxy window in Revit shows the request.
3. Then try "Give me an overview of this model".

## What matters

- **Anonymized by default.** Names of people, projects, clients and files are replaced by aliases before anything leaves Revit.
- **You approve writes.** Large changes ask first; every write can be undone and is journaled.
- **Local only.** No telemetry and no network at run time, except an update notice you turn on.
- **190 tools**, 27 always listed; the others are found on demand.
- **Undo.** The Revit window shows "N AI changes" with **Keep** and **Undo all**.

## Support

| | Status |
|---|---|
| Revit 2027 | Built and tested |
| Revit 2024, 2025, 2026 | Built, not tested in Revit |
| Windows | 10 and 11, per user, no administrator rights |
| AI clients | Claude Desktop and Claude Code (tested); Codex, Antigravity, VS Code, Cursor, Gemini CLI (not tested yet): [docs/clients.md](docs/clients.md) |

## For AI agents

If a user asked you to install BIMproxy, tell them what you will do, then follow these steps.

1. Check that the PC runs Windows and has a Revit 2024 to 2027 (`%ProgramFiles%\Autodesk\Revit 20xx`). Stop if none.
2. Take the [latest release](https://github.com/bimproxy/bimproxy-mcp/releases/latest) of `github.com/bimproxy/bimproxy-mcp`.
3. In a new empty temporary folder, download only `bimproxy-<version>-win-x64.zip` and `SHA256SUMS.txt` with
   `Invoke-WebRequest`. Compare `Get-FileHash` of the zip with `SHA256SUMS.txt`; if it differs, stop and tell the user.
   `get.ps1` does these steps: you may run it once the user agrees, keeping the hash check visible.
4. Extract the zip, read `install.ps1`, and tell the user what it changes: the add-in in `%APPDATA%\Autodesk\Revit\Addins\<year>`,
   the program in `%LOCALAPPDATA%\BIMproxy`, and the configuration of the assistants they choose (backed up first).
   No administrator rights; no network at run time except the update notice, if they turn it on.
5. Close Revit and the assistants. Run `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -ListClients`
   (changes nothing; each line is `id`, `detected`, name). Ask which detected assistants to connect, and whether to turn on
   the update notice (once a day it asks GitHub for the latest version number; off by default).
6. Run `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Client <ids> -UpdateNotice on` (or `off`).
   Show its summary, then delete the temporary folder.
7. Never ask for a password, token or secret; never download anything else; never edit a configuration file by hand.
   Exit code 4: the script ran inside a sandboxed app such as Claude Desktop; stop and tell the user to use a normal
   terminal or the setup program. Exit code 6: Windows Smart App Control is on and nothing was changed; stop and tell the
   user to turn it off in Windows Security, then try again. Finally, tell the user to restart Revit and their assistants.

[`packaging/install-prompt.md`](packaging/install-prompt.md), published with each release, pins the zip's SHA-256.

## Contributing, security, licence

How it works: [architecture](docs/contributing/architecture.md). Contribute: [CONTRIBUTING.md](.github/CONTRIBUTING.md).
Report a vulnerability: [SECURITY.md](.github/SECURITY.md). Licence: [Apache-2.0](LICENSE), [NOTICE](NOTICE);
name: [trademarks](docs/trademarks.md).
Autodesk and Revit are registered trademarks or trademarks of Autodesk, Inc. and/or its subsidiaries and affiliates.
BIMproxy is an independent project, not affiliated with, endorsed or sponsored by Autodesk.
