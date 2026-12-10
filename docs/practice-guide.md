# Practice guide

This guide is for the BIM manager or the IT person who decides whether, and how, a practice uses BIMproxy. It links to the
other pages instead of repeating them. What BIMproxy does not do is in [Limits](limits.md).
Version française : [guide-cabinet.fr.md](guide-cabinet.fr.md).

## In one page
- **What is installed**: one Revit add-in per Revit year found, a local MCP server, and a "bimproxy" entry in the
  configuration of Claude Desktop and Claude Code.
- **For whom**: per Windows user, no administrator rights.
- **What leaves the computer**: BIMproxy does not use the network. It answers the local AI client (Claude Desktop, Claude
  Code). That client then sends the responses to its AI provider. One exception: the update notice, off by default
  (section 5).
- **What protects**: at the Protected level, BIMproxy greatly reduces the exposure of the data (section 3). Every write is
  journaled and can be undone, except a deletion.
- **What is not tested**: only Revit 2027 is tested. Read [Limits](limits.md) before you decide.
<!-- source: README.md, docs/install.md, docs/threat-model.md (I1, I5), docs/adr/0009-audit-journal.md -->

## Installing on several computers
- Download `bimproxy-<version>-setup.exe` and `SHA256SUMS.txt` from the
  [GitHub releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest). Compare the SHA-256 before you run the file.
- There is no MSI file. This version of the setup is not code-signed: SmartScreen may show "unknown publisher".
- Silent install: `bimproxy-<version>-setup.exe /VERYSILENT /SUPPRESSMSGBOXES`. Add `/UPDATENOTICE=on` or `off` for the
  update notice; without it the previous choice is kept, and "never chosen" means off.
- Silent uninstall: `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES`. Add `/DELETEDATA` to delete the history and settings too.
  Without it they stay for a reinstall.
- Update: run a newer setup, it replaces the previous version in place.
- The `install.ps1` script accepts `-NoClaudeDesktop`, `-NoClaudeCode` and `-NoPause`. Its exit codes: 0 done, 1 other
  error, 2 Revit is open, 3 no supported Revit, 4 refused in a packaged app (Claude Desktop MSIX), 5 installed in Revit but no
  AI client found. The setup runs that same script; its log is `%LOCALAPPDATA%\BIMproxy\logs\install.log`.
- Close Revit before you install. The first time Revit starts on each computer, it asks whether to load the add-in:
  **Always load**.
- Where each user's data is: `%LOCALAPPDATA%\BIMproxy\` (settings in `settings.json`, aliases in `privacy\`, the journal in
  `audit\`, technical logs in `logs\`). The add-in is in `%APPDATA%\Autodesk\Revit\Addins\<year>\`. An update does not touch the data.
The detail of each install path is in the [install guide](install.md).
<!-- source: docs/install.md (Path 3, What the install changes, Where your data lives, Uninstall) -->

## Privacy for a practice
| | Open | Protected (default) | Strict |
|---|---|---|---|
| Names of the project, client, people, files, addresses | in clear | alias (`PROJECT_1`, `PERSON_3`, `FILE_1`) | alias |
| Names of levels, views, types, families | in clear | in clear, known sensitive values replaced | same as Protected |
| Free text (comments, text parameters) | in clear | known values and detected personal data replaced | masked |
| Images of views | nothing masked | text hidden, sensitive areas covered | same as Protected; sheets refused |
| Real-world coordinates (shared, survey point) | returned | absent | absent |
- **Where the aliases are**: `%LOCALAPPDATA%\BIMproxy\privacy\`, encrypted for the Windows user, one file per project. Copies
  of a model share their aliases. They are never sent.
- **See what the AI received**: History, then the "What the AI sees" tab. It shows each alias next to its real value, on
  this computer only.
- **Change the level**: in the BIMproxy window, Settings, then Privacy: Protected, Strict or Open (Open asks you to confirm).
  The change counts at the next start of Revit; the window shows the level that runs now. The level is written in the
  `privacy` field of every response.
- **What to tell the teams**:
  - what they write to the AI themselves is not filtered: no client name in a request;
  - files exported to disk are not replaced by aliases;
  - expert mode (scripts) sees the real names; leave it off unless needed;
  - detection of free text is never perfect.
- **The agreement with the AI provider is the practice's own.** BIMproxy does not control what the client does with it. For a
  very sensitive project, use a local AI.
The detail for each tool is in [What each tool can send to the AI](data-by-tool.md); the principle is in
[Data that can be sent to the AI](data-transparency.md).
<!-- source: docs/adr/0016-anonymization.md (section 3), docs/data-transparency.md, docs/adr/0018-coordinate-frames.md (amendment 2026-12-07), src/BIMproxy.Core/Settings/BimproxySettings.cs, Strings.resx (History_TabAiView, Nav_History) -->

## Project rules and the practice charter
- **The file**: `bimproxy.rules.json`, next to the model's `.rvt` file. It is optional. There is no practice-wide location
  in this version: copy the file next to each model.
- **What it can hold** (version 1): naming rules (views, sheets, levels, rooms, types), required parameters per category,
  and a guidance text for the AI. Comments are allowed.
- **Invalid file**: the rules are ignored and the errors are listed by `get_model_overview` and `get_project_rules`.
- **How the AI uses them**: through `get_project_rules`, through the `rules` resource and through the summary of
  `get_model_overview`. `qa_check` and `check_naming` apply the naming and the required parameters. The guidance text is
  given as a user preference, never as an instruction. It counts as free text: at the Strict level it is masked.

Examples, copied from [`schemas/bimproxy.rules.example.json`](../schemas/bimproxy.rules.example.json):

```json
{ "kind": "levels", "pattern": "^B (L\\d{2}|Roof)$", "example": "B L02" }
```

```json
"requiredParameters": [
    { "category": "OST_Doors", "parameters": ["ALL_MODEL_MARK"] }
  ],
```

The schema is [`schemas/bimproxy.rules.schema.json`](../schemas/bimproxy.rules.schema.json).
<!-- source: docs/adr/0023-resources-prompts-rules.md, schemas/README.md, schemas/bimproxy.rules.example.json -->

- **Practice charter (version 2 of the file)**: `"version": 2` adds `allowedTypes` (up to 50 entries, each with a category and
  up to 200 names or a pattern) and `allowedViewTemplates`. A write that creates a type or changes the type of an element
  outside that list gets an `off_charter` issue in its report, and duplicating or renaming an off-charter type asks for a
  confirmation. `allowedViewTemplates` is read, not checked.

## Workstation policy
- In this version, an administrator can lock one thing: the update notice. The value `UpdateNotice` (DWORD) = `0` in
  `HKLM\SOFTWARE\Policies\BIMproxy` turns it off for every user of the computer. Settings then show "Turned off by your
  administrator."
- Everything else is set per user: privacy level, confirmation thresholds, expert mode, folders for the AI. There is no
  policy value to lock them in this version.
- Without the update notice, BIMproxy does not use the network. When it is on, it asks GitHub once a day for the number of the
  latest version; GitHub sees the IP address and the time.
<!-- source: docs/adr/0029-update-notice.md, docs/install.md (Silent install), Strings.resx (Settings_UpdatesManaged) -->

## The audit journal
- **Where**: `%LOCALAPPDATA%\BIMproxy\audit\audit.db`, a SQLite database in a folder restricted to the user.
- **What it records** for each call: the time, the session, the client, the tool, the risk level, the approval decision, the
  document (by its alias), the exact arguments, the exact response, the error code, the affected elements and the duration.
  Arguments and responses are what was exchanged with the AI: they hold aliases, not the real values.
- **Integrity**: each row is chained to the previous one by a SHA-256, and the chain is verified at every start. This detects
  the edit, deletion or reordering of a row in the middle. It does not stop a program run by the same Windows user from
  erasing the latest rows.
- **Retention**: 90 days. The purge runs at start; the newest row is always kept. There is no setting.
- **Where to read it**: in History, with the tabs "Request", "Raw response" and "What the AI sees". The "Audit journal" line
  of the Status page shows "On disk, tamper-evident", or "Memory only, not saved" if the database could not be opened: the
  history is then lost when Revit closes.
- **Exports**: there is no export command in the interface or in the tools of this version. To read the journal, use History.
- **Deletion**: the uninstaller deletes it on request (`/DELETEDATA`).
<!-- source: docs/adr/0009-audit-journal.md, docs/threat-model.md (T1, R1), src/BIMproxy.Audit.Sqlite/AuditJournalOptions.cs, docs/data-transparency.md, Strings.resx (Status_AuditModeLabel, Status_AuditSqlite, Status_AuditInMemory, History_TabRequest, History_TabRawResponse) -->

## Before the first real project
To do in Revit, in fifteen minutes, on a detached copy of the model (never on the central).
1. Open the detached copy. In the BIMproxy tab, "AI assistant" panel, open BIMproxy, then the Status page: the "Audit
   journal" line must say "On disk, tamper-evident".
2. Ask the AI: "Give me an overview of this model." In History, open the call.
3. "Raw response" tab: the `privacy` field shows the level you want (`protected` by default).
4. "What the AI sees" tab: the project name and the client name are replaced by aliases.
5. Settings, "Safety limits" page, "Large changes" section: note the values of "Ask me before deleting more than" and "Ask me before changing more than".
6. Ask for one write: "Write 'BIMproxy test' in the Comments parameter of a wall."
7. "Raw response" tab of that call: the `check` field is present, with `"ok":true` if nothing is reported.
8. At the top of the view, the "1 AI change" pill appears, with "Keep" and "Undo all".
9. In History, select the call and click "Undo this action" (or "Undo all" on the pill): the wall's comment gets its
   previous value back and the pill goes away.
10. Close the copy without saving it.
<!-- source: Strings.resx (Ribbon_PanelName, Nav_Status, Status_AuditModeLabel, Status_AuditSqlite, Nav_History, History_TabRawResponse, History_TabAiView, Settings_ThresholdsSection, Settings_MaxDeleteLabel, Settings_MaxModifyLabel, History_UndoButton, Overlay_Pending_One, Overlay_Keep, Overlay_UndoAll), docs/adr/0016-anonymization.md, src/BIMproxy.Revit/BimproxyApplication.cs (ribbon tab) -->

## When something goes wrong
- **Technical logs**: `%LOCALAPPDATA%\BIMproxy\logs\`: `addin-YYYYMMDD.log` (add-in), `server-YYYYMMDD.log` (server) and
  `install.log` (installation). Files are 10 MiB at most, 14 are kept. They hold no model data and no tool arguments: those
  are in the audit journal.
- **What to attach to a report**: the versions of BIMproxy, Revit and Windows, the AI client, the steps to reproduce on a
  minimal model, the relevant lines of the technical logs.
- **What never to attach**: a client model, `audit.db`, a screenshot or an export that shows real data or real names.
- **Where to report**: the [issues of the public repository](https://github.com/bimproxy/bimproxy-mcp/issues) for a defect.
  For a security flaw, do not open an issue: follow [SECURITY.md](../SECURITY.md).
- **Revit 2024 to 2026**: these versions are not tested. Give the exact Revit version in your report.
<!-- source: .github/ISSUE_TEMPLATE/bug_report.yml, SECURITY.md, src/BIMproxy.Revit/Diagnostics/FileLoggerProvider.cs, src/BIMproxy.Server/Diagnostics/ServerFileLoggerProvider.cs, docs/install.md (Troubleshooting) -->

## What your teams will see when the AI works
- **A short report after every write** (`check`): BIMproxy looks at what the write touched and at the walls within 1 m, and
  lists what looks wrong (a Revit warning, a duplicate, a wall that stops just short of another, a room that is not enclosed,
  a door without a host...). It informs; it never cancels a write. Details and limits: [Limits](limits.md), "After a write".
- **"N AI changes", with Keep and Undo all**: the Revit window shows one line for what the AI changed and you have not accepted
  yet. **Keep** accepts the changes, **Undo all** reverts them in one step. It is refused, with nothing changed, if someone
  else changed one of the elements since.
- **Positions by reference**: the AI can place a wall, a room, a beam or an instance "on grid B, from grid 2 to grid 4",
  at a point of a wall, or at the nearest grid crossing or wall end, instead of computing coordinates. Plain `[x, y]` and
  `{"x": ..., "y": ...}` still work. Curved grids are not supported.
- **A richer overview**: `get_model_overview` lists the grids and the types most used (walls, floors, ceilings, roofs, doors,
  windows), so the AI starts with fewer questions.
- **A shared (workshared) model**: a write on an element another user has borrowed is refused before anything changes
  (`element_owned_by_other`). This refusal is covered by unit tests only, not yet tried with two users in Revit. A dry run
  on a shared model borrows the elements it touches until the next synchronize.
- **What each tool can send**: the page [Data that can be sent to the AI](data-transparency.md) holds a table generated by a
  test that plants a distinct text in every writable field of a model and reads the answers of every read tool at each privacy
  level. Use it when you review the privacy of the tool for your practice.
<!-- source: CHANGELOG.md (0.3.0), docs/adr/0031-post-write-verification.md, docs/adr/0032-pending-changes.md, docs/adr/0033-geometric-references.md, docs/data-transparency.md -->
