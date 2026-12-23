# Installing BIMproxy

BIMproxy 0.4.1 installs per user, with no administrator rights. It uses no network at run time, except the update notice
if you turn it on. Only the one-command path downloads anything: the release files. Every path installs the same files.

Supported: Windows 10/11 and Autodesk Revit 2024 to 2027 (only the versions found on the PC are installed).
**Tested on Revit 2027; built for 2024–2026, not tested in Revit.** The add-in is installed for Revit 2024, 2025 and 2026
but has only run inside Revit 2027. On an earlier version, work on a copy of your project and tell us what you see.
Autodesk and Revit are trademarks of Autodesk, Inc.; BIMproxy is an independent project, not affiliated with Autodesk
(see [trademarks.md](trademarks.md)).

| Choose | If you want | Section |
|---|---|---|
| One command | the fastest way, from Windows PowerShell | [One command](#one-command) |
| Setup program | a classic installer with a window | [Setup program](#setup-program) |
| An AI agent | Claude Code or another agent to install it | [Ask an AI agent](#ask-an-ai-agent) |
| Zip | to read and run the scripts yourself | [Zip](#zip) |

Which assistants can be connected, and how to do it by hand: [clients.md](clients.md).

## Download and verify

Releases are on the [GitHub Releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest) page:

- `bimproxy-0.4.1-setup.exe`: the setup program.
- `bimproxy-0.4.1-win-x64.zip`: the same files, for a manual install.
- `get.ps1`: the one-command installer.
- `SHA256SUMS.txt`: the expected SHA-256 of these files.

Check the SHA-256 before you run anything, from the download folder:

```powershell
Get-FileHash .\bimproxy-0.4.1-setup.exe -Algorithm SHA256
```

It must match `SHA256SUMS.txt`. If it differs, do not run the file: download it again.

**This version is not code-signed yet.** Windows SmartScreen may show "Windows protected your PC" or "unknown publisher":
click **More info**, then **Run anyway**, once the SHA-256 matches. Revit also asks once whether to load the add-in (see
[After the install](#after-the-install)). Both warnings are expected.

## One command

In a normal Windows PowerShell window (not the terminal of a sandboxed app such as Claude Desktop), with Revit closed:

```powershell
irm https://github.com/bimproxy/bimproxy-mcp/releases/latest/download/get.ps1 | iex
```

1. `get.ps1` is a release asset: what runs is the copy published with the latest release, never the repository's current
   file. Open the URL in a browser to read it first.
2. It exits with code 4 inside a sandboxed app and 6 when Smart App Control is on, like `install.ps1`, before downloading
   anything.
3. It downloads the release zip and `SHA256SUMS.txt` with `Invoke-WebRequest` into a new temporary folder, **checks the
   SHA-256** of the zip and stops if it differs (exit 7, nothing installed).
4. It extracts the zip and runs `install.ps1 -Client all`: every detected assistant is connected. The update notice stays
   off unless you add `-UpdateNotice on`
   (`& ([scriptblock]::Create((irm https://github.com/bimproxy/bimproxy-mcp/releases/latest/download/get.ps1))) -UpdateNotice on`;
   `-Client <ids>` works the same way). It shows the summary and deletes the temporary folder. The exit code is
   `install.ps1`'s.

It avoids the "downloaded from the Internet" mark: `Invoke-WebRequest` sets none, and `install.ps1` removes it from every
installed file anyway, so Revit 2024 loads the add-in and SmartScreen does not flag the server. It does not avoid Revit's
"Always load" question, which comes from the unsigned add-in. Smart App Control, if on, blocks BIMproxy (not code-signed
yet) even without the Internet mark: the installer stops (exit 6) before changing anything.

## Ask an AI agent

1. Paste this into Claude Code or any AI agent with a terminal:
   `Install BIMproxy, the Revit MCP server, from https://github.com/bimproxy/bimproxy-mcp, following its steps for AI agents.`
   The README holds the steps ([For AI agents](../README.md#for-ai-agents)). Or paste the `install-prompt.md` published
   with the release: the same steps with the SHA-256 of the zip pinned.
2. The agent tells you what it will do, downloads the zip, **checks its SHA-256** against the published value (it stops if
   they differ), extracts it in a temporary folder, reads `install.ps1`, runs `install.ps1 -ListClients`, and asks which
   detected assistants to connect and whether to turn on the update notice. Then it runs
   `install.ps1 -Client <ids> -UpdateNotice on|off`, shows the summary and deletes the temporary folder.
3. It never asks for a password, a key or a token.
4. Claude Desktop installed as a Windows app package (MSIX) runs the commands of its Code tab in a private container,
   where files written under `%LOCALAPPDATA%` would not be a real install. `install.ps1` detects it, changes nothing and
   exits with code 4: run `bimproxy-<version>-setup.exe`, or `install.ps1` from a normal Windows PowerShell window. If an
   earlier install left a private copy in `%LOCALAPPDATA%\Packages\Claude_*\LocalCache`, the installer and uninstaller
   rename it to `*.shadowed-<timestamp>` (never delete it); otherwise Claude Desktop would keep starting the old server.

## Zip

1. Download `bimproxy-0.4.1-win-x64.zip` and compare its SHA-256 with `SHA256SUMS.txt`
   (`Get-FileHash <file> -Algorithm SHA256`).
2. Extract it, close Revit, quit Claude Desktop.
3. List the detected assistants, then connect the ones you choose:
   `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -ListClients`, then
   `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Client <ids>` (`-Client all`, `-Client none`;
   `-WhatIf` changes nothing). Without `-Client`, Claude Desktop and Claude Code are connected when found.
   Details: [clients.md](clients.md).

## Setup program

`bimproxy-<version>-setup.exe` is a per-user setup, **not code-signed yet**: Windows may show "unknown publisher" (click
More info, then Run anyway). It runs the same `install.ps1`, hidden, and installs exactly the same files.

- **Screens.** Three calm screens: welcome (what will be installed, found on this PC), installing, done (four next steps,
  the last one a first question to ask Claude). No path, component or licence page: Apache-2.0 needs no acceptance, and
  `LICENSE` and `NOTICE` are installed next to the uninstaller. It follows the Windows language (English or French) and
  light or dark mode.
- **Where it installs**, with no path page on purpose: `%APPDATA%\Autodesk\Revit\Addins\<year>\` (the only place Revit
  reads user add-ins), `%LOCALAPPDATA%\BIMproxy\` (server and uninstaller) and the MCP entries of Claude Desktop and
  Claude Code (the only places the AI clients read). No administrator rights.
- **If Revit is open**, it shows one line and a Retry button: close Revit, click Retry. Claude Desktop may stay open: the
  last screen offers a restart button for the connected desktop assistants that are running (Claude Desktop, Antigravity,
  VS Code, Cursor; the editors get a normal close and are never force-closed), and **Later** closes the setup.
- **If no supported Revit is found, or on a failure**, nothing is installed (see `%LOCALAPPDATA%\BIMproxy\logs\install.log`).
- **If no AI assistant is found**, the add-in is still installed and the last screen says so, with the log path.
- **Uninstall:** Windows Settings > Apps > "BIMproxy" (publisher "The BIMproxy Authors"). One window in the look of the
  setup, with the choice **Also delete my BIMproxy history and settings** (unchecked: they stay in `%LOCALAPPDATA%\BIMproxy`
  for a later reinstall), then a done screen. It runs `uninstall.ps1`; Revit must be closed (Retry). Silent:
  `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES` (add `/DELETEDATA` to delete the history and settings too).
- **It keeps** only `uninstall.ps1`, `install-lib.ps1`, `restart-claude.ps1`, `restart-apps.ps1`, the licence files, the
  icon and its uninstaller in `%LOCALAPPDATA%\BIMproxy\setup\`.
- **Upgrade:** run a newer setup; it replaces the previous version in place (the AppId GUID is
  `11646AB5-67D4-48B7-BC68-729884B6554E` and must never change).
- **Silent install (IT):** `bimproxy-<version>-setup.exe /VERYSILENT /SUPPRESSMSGBOXES`. Add `/UPDATENOTICE=on` or `off`;
  without it the previous choice is kept, and never chosen means off.
- **Update notice:** the welcome screen has the box **Tell me when a new version is out** (unchecked by default; also in
  the BIMproxy settings in Revit, section Updates). When on, the add-in asks GitHub once a day for the number of the
  latest version and the BIMproxy menu shows **BIMproxy X is available**. Nothing else is sent and nothing is downloaded.
  IT can turn it off for everyone: `HKLM\SOFTWARE\Policies\BIMproxy`, `UpdateNotice` (DWORD) = `0`.
  See [adr/0029-update-notice.md](adr/0029-update-notice.md).

## After the install

1. Restart the assistants you connected (for Claude Desktop, quit it fully, then reopen it).
2. Start Revit. It asks whether to load the BIMproxy add-in, because this version is not code-signed yet: click
   **Always load**. This is asked once.
3. Open a model and ask your assistant to call `get_model_overview`. Work on a copy of your project.
4. A first test: ask "List the levels of my model".
5. A card in Revit waits for your click before the AI deletes existing elements or runs a script ("Approve in Revit", in
   Settings, "Your approval"; on for new installs). An upgrade keeps your settings. See [Limits](limits.md#approval-in-revit).

## Troubleshooting

- **"Smart App Control is on" (code 6).** Smart App Control blocks every program that is not code-signed, and this version
  is not code-signed yet: it would install but never start, so the installer changes nothing and stops. Wait for a signed
  version, or turn Smart App Control off in Windows Security (App and browser control > Smart App Control settings).
  That lowers a Windows protection: it is your choice. In evaluation mode the install goes on, but BIMproxy will be
  blocked if Windows turns Smart App Control on.
- **SmartScreen blocks the installer.** It is not code-signed yet. Check its SHA-256 against `SHA256SUMS.txt`, then click
  **More info** and **Run anyway**.
- **The SHA-256 differs from `SHA256SUMS.txt`.** Do not run the file. Download it again; if it still differs, open an issue.
- **Nothing happens when you ask Claude.** Revit must be open with a model, and Claude Desktop must have been quit fully
  and reopened after the install. Check that Claude lists a `bimproxy` server in its tools.
- **Revit shows a security question at start.** Expected: click **Always load** (asked once).
- **Code 5, or "no AI assistant found".** BIMproxy is installed in Revit and works, but neither Claude Desktop nor Claude
  Code was found to connect it to. Install one of them, then run the installer again.
- **The window closes before you can read it.** Right-click > Run with PowerShell waits for Enter at the end; from a
  terminal, read `%LOCALAPPDATA%\BIMproxy\logs\install.log`.
- **Revit is open, or an AI client uses BIMproxy (code 2).** Close Revit, then run the installer again.
- **Revit 2024, 2025 or 2026 shows an error or no BIMproxy menu.** These versions are built but not tested yet: open an
  issue with your Revit version and the logs in `%LOCALAPPDATA%\BIMproxy\logs`.
- **Still stuck?** Open an issue on [GitHub](https://github.com/bimproxy/bimproxy-mcp/issues) with the BIMproxy, Revit and
  Windows versions. Never attach a customer model.

## What the installer changes

| What | Where |
|---|---|
| Add-in (per Revit year found) | `%APPDATA%\Autodesk\Revit\Addins\<year>\BIMproxy\` and `BIMproxy.addin` |
| MCP server | `%LOCALAPPDATA%\BIMproxy\server\` |
| Claude Desktop | only the `mcpServers.bimproxy` entry of `claude_desktop_config.json` (classic `%APPDATA%\Claude\` and packaged `%LOCALAPPDATA%\Claude-Data\<id>\`); a `.bak-<date>` backup is written first |
| Claude Code | user-scope MCP server `bimproxy`, if the `claude` command is on the PATH |
| Other assistants (only with `-Client`) | the `bimproxy` entry of the config file of Codex, Antigravity, VS Code, Cursor or Gemini CLI, listed in [clients.md](clients.md); `<file>.bimproxy-<timestamp>.bak` backup first |
| Install log | `%LOCALAPPDATA%\BIMproxy\logs\install.log` |

Revit years are detected from `C:\Program Files\Autodesk\Revit <year>\Revit.exe` or an existing add-ins folder. Before
`claude_desktop_config.json` changes, a `.bak-<date>` copy is written next to it (the 3 latest are kept); an invalid file,
or an `mcpServers` that is not an object, is left untouched. Options: `-NoClaudeDesktop`, `-NoClaudeCode`; `-NoPause`
never waits for a key. Run it again to upgrade.

Exit codes: 0 done, 1 other error, 2 Revit is running, 3 no supported Revit found, 4 refused inside a packaged app, 5
installed in Revit but no AI client (Claude Desktop, Claude Code) found to connect, 6 Windows Smart App Control is on and
blocks this unsigned version (nothing is changed).

## Where your data lives

Settings, aliases, the privacy dictionary and the audit journal live next to the server in `%LOCALAPPDATA%\BIMproxy\`.
Install and upgrade never touch them.

## Uninstall

From the setup: Windows Settings > Apps > "BIMproxy" > Uninstall (see [Setup program](#setup-program)). Otherwise, or from
the zip: `powershell -NoProfile -ExecutionPolicy Bypass -File uninstall.ps1` (from the zip, or any copy of it). It removes
the add-in folders and manifests, the server folder and the `bimproxy` MCP entry of every assistant (with a backup).

Your data is kept. Add `-RemoveUserData` to delete it too: the data folder, the private copies and `*.shadowed-*` folders
of a packaged Claude Desktop, the data of the former product name and the `claude_desktop_config.json.bak-*` backups. It
also deletes the `<file>.bimproxy-*.bak` backups the installer wrote next to the config of each assistant, and nothing
else. If `mcpServers` is empty after the entry is removed it is removed too, and a Claude config file that held nothing
but BIMproxy is deleted (a backup is written first).
