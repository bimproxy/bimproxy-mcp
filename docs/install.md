# Installing BIMproxy

BIMproxy 0.3.0 installs per user, with no administrator rights and no network access at install or run time (except
the update notice, only if you turn it on: see below). All the
install paths below install exactly the same files.

Supported: Windows 10/11, Autodesk Revit 2024 to 2027 (only the versions found on the PC are installed).
**Tested on Revit 2027; built for 2024–2026, not tested in Revit.** The add-in compiles for Revit 2024, 2025 and 2026
and is installed for them, but it has only been run inside Revit 2027. If you use an earlier version, work on a copy of
your project and tell us what you see. Autodesk and Revit are trademarks of Autodesk, Inc.; BIMproxy is an independent
project, not affiliated with Autodesk (see [TRADEMARKS.md](../TRADEMARKS.md)).

## Download and verify

Download from the [GitHub Releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest) page:

- `bimproxy-0.3.0-setup.exe`: the installer (recommended, Path 3 below).
- `bimproxy-0.3.0-win-x64.zip`: the same files for a manual install (Path 2).
- `SHA256SUMS.txt`: the expected SHA-256 of both files.

Check the SHA-256 before you run anything. In PowerShell, from the download folder:

```powershell
Get-FileHash .\bimproxy-0.3.0-setup.exe -Algorithm SHA256
```

The value must be the one in `SHA256SUMS.txt`. If it differs, do not run the file: download it again.

**This version is not code-signed yet.** Windows SmartScreen may show "Windows protected your PC" or "unknown
publisher": click **More info**, then **Run anyway**, once you have checked the SHA-256. Revit also asks once whether to
load the add-in (see [After the install](#after-the-install)). Both warnings are expected.

## Path 1: prompt install (Claude Code)

1. Open the install prompt published on bimproxy.com and paste it into Claude Code. Or simply give Claude Code the
   link `https://github.com/bimproxy/bimproxy-mcp` and ask it to install BIMproxy: the README holds the same steps for it.
2. Claude Code tells you what it will do, downloads the zip, **checks its SHA-256** against the published value
   (it stops if they differ), extracts it in a temporary folder, runs `install.ps1`, shows the summary and
   deletes the temporary folder.
3. It never asks for a password, a key or a token.
4. Claude Desktop installed as a Windows app package (MSIX) runs the commands of its Code tab in a private container,
   where files written under `%LOCALAPPDATA%` would not be a real install: `install.ps1` detects it, changes nothing
   and exits with code 4. Run `bimproxy-<version>-setup.exe`, or `install.ps1` from a normal Windows PowerShell window.
   If an earlier install left a private copy in `%LOCALAPPDATA%\Packages\Claude_*\LocalCache`, the installer and
   uninstaller rename it to `*.shadowed-<timestamp>` (never delete it), otherwise Claude Desktop would keep starting
   that old server.

## Path 2: manual (zip)

1. Download `bimproxy-0.3.0-win-x64.zip` (see above) and compare its SHA-256 with `SHA256SUMS.txt`
   (`Get-FileHash <file> -Algorithm SHA256`).
2. Extract it, close Revit, quit Claude Desktop.
3. Run `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1`.

## Path 3: classic setup (`bimproxy-<version>-setup.exe`, recommended)

A per-user setup, **not code-signed yet**: Windows may show "unknown publisher" (click More info, then Run anyway).
Three calm screens: welcome (what will be installed, found on this PC), installing, done (four next steps, the last one a first question to ask Claude). There is no path, component or licence page: Apache-2.0 needs no acceptance, and `LICENSE` and `NOTICE` are installed next to the uninstaller. It follows the Windows language (English or French) and the light or dark mode. It installs exactly the same files by running the same
`install.ps1` hidden; if Revit is open it shows one calm line and a Retry button (close Revit, click Retry; Claude Desktop may stay open: the last screen offers **Restart Claude**, and **Later** closes the setup), if no supported Revit is found, or on a failure (see `%LOCALAPPDATA%\BIMproxy\logs\install.log`), nothing is installed. Where it installs, on purpose without a path page: `%APPDATA%\Autodesk\Revit\Addins\<year>\` (the only place Revit reads user add-ins), `%LOCALAPPDATA%\BIMproxy\` (server and uninstaller) and the MCP entries of Claude Desktop and Claude Code (the only places the AI clients read). No administrator rights.

- Uninstall: Windows Settings > Apps > "BIMproxy" (publisher "The BIMproxy Authors"). One window in the look of the setup, with the choice **Also delete my BIMproxy history and settings** (unchecked: they stay in `%LOCALAPPDATA%\BIMproxy` for a later reinstall), then a done screen. It runs `uninstall.ps1`; Revit must be closed (Retry). Silent: `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES` (add `/DELETEDATA` to delete the history and settings too).
- It keeps only `uninstall.ps1`, `install-lib.ps1`, `restart-claude.ps1`, the licence files, the icon and its uninstaller in `%LOCALAPPDATA%\BIMproxy\setup\`.
- Upgrade: run a newer setup; it replaces the previous version in place (the setup's AppId GUID is
  `11646AB5-67D4-48B7-BC68-729884B6554E` and must never change).
- Silent install (IT): `bimproxy-<version>-setup.exe /VERYSILENT /SUPPRESSMSGBOXES` (add `/UPDATENOTICE=on` or `off`;
  without it the previous choice is kept, never chosen means off).
- Update notice: the welcome screen has the box **Tell me when a new version is out** (unchecked by default; also in
  the BIMproxy settings in Revit, section Updates). When on, the add-in asks GitHub once a day for the number of the
  latest version and the BIMproxy menu shows **BIMproxy X is available**. Nothing else is sent and nothing is
  downloaded. IT can turn it off for everyone: `HKLM\SOFTWARE\Policies\BIMproxy`, `UpdateNotice` (DWORD) = `0`.
  See [adr/0029-update-notice.md](adr/0029-update-notice.md).

## After the install

1. Restart Claude Desktop (quit it fully, then reopen it).
2. Start Revit. It asks whether to load the BIMproxy add-in, because this version is not code-signed yet:
   click **Always load**. This is asked once.
3. Open a model and ask your assistant to call `get_model_overview`. Work on a copy of your project.
4. A first test: in Claude, ask "List the levels of my model".

## Troubleshooting

- **The installer stops with "Smart App Control is on" (code 6).** Windows Smart App Control blocks every program that is
  not code-signed, and this version of BIMproxy is not code-signed yet: it would install but never start, so the
  installer changes nothing and stops. Options: wait for a signed version, or turn Smart App Control off in Windows
  Security (App and browser control > Smart App Control settings). Turning it off lowers a Windows protection: it is your choice. If Smart App Control is in evaluation mode the install
  goes on, but BIMproxy will be blocked if Windows turns it on.
- **Windows SmartScreen blocks the installer.** The installer is not code-signed yet. Check its SHA-256 against
  `SHA256SUMS.txt`, then click **More info** and **Run anyway**.
- **The SHA-256 differs from `SHA256SUMS.txt`.** Do not run the file. Download it again from the Releases page; if it
  still differs, open an issue.
- **Nothing happens when you ask Claude.** Revit must be open with a model, and Claude Desktop must have been quit
  fully and reopened after the install. Check that Claude lists a `bimproxy` server in its tools.
- **Revit shows a security question at start.** Expected: click **Always load** (asked once).
- **The installer ends with code 5, or says no AI assistant was found.** BIMproxy is installed in Revit and works, but
  neither Claude Desktop nor Claude Code was found to connect it to. Install one of them, then run the installer again.
- **The window closes before you can read it.** Right-click > Run with PowerShell waits for Enter at the end; from a
  terminal, read the log `%LOCALAPPDATA%\BIMproxy\logs\install.log`.
- **Revit is open or an AI client uses BIMproxy.** Close Revit, then run the installer again (code 2).
- **Revit 2024, 2025 or 2026 shows an error or a missing BIMproxy menu.** These versions are built but not tested yet:
  open an issue with your Revit version and the log `%LOCALAPPDATA%\BIMproxy\logs`.
- **Still stuck?** Open an issue on [GitHub](https://github.com/bimproxy/bimproxy-mcp/issues) with the BIMproxy, Revit
  and Windows versions. Never attach a customer model.

## What the installer changes

| What | Where |
|---|---|
| Add-in (per Revit year found) | `%APPDATA%\Autodesk\Revit\Addins\<year>\BIMproxy\` and `BIMproxy.addin` |
| MCP server | `%LOCALAPPDATA%\BIMproxy\server\` |
| Claude Desktop | only the `mcpServers.bimproxy` entry of `claude_desktop_config.json` (classic `%APPDATA%\Claude\` and packaged `%LOCALAPPDATA%\Claude-Data\<id>\`); a `.bak-<date>` backup is written first |
| Claude Code | user-scope MCP server `bimproxy`, if the `claude` command is on the PATH |
| Install log | `%LOCALAPPDATA%\BIMproxy\logs\install.log` |

Revit years are detected from `C:\Program Files\Autodesk\Revit <year>\Revit.exe` or an existing add-ins folder.
Before changing `claude_desktop_config.json` a `.bak-<date>` copy is written next to it (the 3 latest are kept); an invalid file or an `mcpServers` that is not an object is left untouched. Options: `-NoClaudeDesktop`, `-NoClaudeCode`. `-NoPause` never waits for a key. Exit codes: 0 done, 2 Revit is running,
3 no supported Revit found, 4 refused inside a packaged app, 5 installed in Revit but no AI client (Claude Desktop, Claude Code) was found to connect,
6 Windows Smart App Control is on and blocks this unsigned version (nothing is changed), 1 other error. Run it again to upgrade.

## Where your data lives

Settings, aliases, the privacy dictionary and the audit journal live next to the server in
`%LOCALAPPDATA%\BIMproxy\` and are never touched by install or upgrade.

## Uninstall

If you used the setup: Windows Settings > Apps > "BIMproxy" > Uninstall (see Path 3). Otherwise, or from the zip:
`powershell -NoProfile -ExecutionPolicy Bypass -File uninstall.ps1` (from the zip, or from any copy of it)
removes the add-in folders and manifests, the server folder and the `bimproxy` MCP entries (with a backup).
Your data is kept; add `-RemoveUserData` to delete it too: the data folder, the private copies and `*.shadowed-*` folders
of a packaged Claude Desktop, the data of the former product name and the `claude_desktop_config.json.bak-*` backups.
If `mcpServers` is empty after the entry is removed it is removed too, and a Claude config file that held nothing but
BIMproxy is deleted (a backup is written first).
