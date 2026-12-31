# Changelog

Notable changes, by version. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versioning:
[SemVer](https://semver.org/). Tools: [docs/reference/tools](docs/reference/tools/README.md).

## [Unreleased]

### Changed
- Dependencies: ModelContextProtocol 2.4.1 to 2.5.0 and Microsoft.Extensions 10.0.16 to 11.0.1, in the MCP server only. The
  Revit add-in keeps 10.0.16.

## [0.4.1] - 2026-12-23

The AI no longer deletes your existing elements by itself, and the install works in PowerShell from the Microsoft Store.

### Changed
- New installs: the AI no longer deletes existing elements by itself. A card in Revit waits for your click; what the AI
  created in the session stays free to delete. An upgrade keeps your settings.
- "Every time" also covers deletions made inside an ordinary change (a remade roof, for example).
- The deletion card says that Ctrl+Z in Revit undoes it; saving or overwriting a file never promises an undo.
- Settings: the numbers of deletions and changes that need your click sit next to the choice, in "Your approval". The
  "Safety limits" page is now "Automatic pause", for an AI that loops.
- Lower default limits: 20 deletions and 200 changes (were 50 and 500).
- The blue focus ring shows only when you use the keyboard.
- Quieter look: cards and fields without outlines, softer lists, thin scroll bars, a title bar in the colour of the page.

### Fixed
- A refused or failed action is no longer listed as done on the Status page.
- `get.ps1`, `install.ps1` and `uninstall.ps1` no longer refuse to run in PowerShell 7 from the Microsoft Store: only a
  package whose writes Windows redirects (packaged Claude Desktop) is refused.
- Release: `SHA256SUMS.txt` of a signed release lists the `.mcpb` again.

## [0.4.0] - 2026-12-19

Revit 2027 is tested in Revit; 2024, 2025 and 2026 are built but not tested. 190 tools (36 new), still 27 in the list sent
with every conversation. 97.0 % of what the Revit API allows is covered ([coverage](docs/reference/revit-coverage.md)).

### Added
- Install in one command (`get.ps1`), or by asking an AI agent. Details: [docs/install.md](docs/install.md).
- `install.ps1` removes the "downloaded from the Internet" mark from what it installs.
- Codex, Antigravity, VS Code, Cursor and Gemini CLI can be connected (`install.ps1 -Client <ids>`); not tested yet in the real applications.
- Walls on arcs, arcs and holes in floor, ceiling and roof outlines, roof slopes per edge, roofs by extrusion.
- Curtain walls (`get_curtain_grid`, `manage_curtain_wall`), hosted sweeps (`create_hosted_sweep`), toposolids (`manage_toposolid`).
- Cut and uncut geometry, wall location line, attach and detach (`modify_wall`).
- Sketches: `get_sketch` reads the loops of a floor, roof, ceiling or opening; `edit_sketch` redraws them.
- Checking its own work: `get_element_geometry` (faces), `capture_view` framing, `qa_check` filtered by element, zone and failure.
- School extension tasks: 21 of 22 runs passed (11 tasks, 2 passes), with no leak and no internal error.
- `report_task` leaves a task report in the BIMproxy panel, with links that select the elements.
- Expert mode: `describe_revit_api` looks up the installed Revit API; script modules (`manage_script_modules`) save an approved script.
- Scripts report Revit's failures, changes by category, an `input` object and unit helpers.
- Structure: slanted columns, braces, load combinations, rebar shapes and reinforcement, framing systems, structural joints.
- Architecture: openings, railings, U-shaped and spiral stairs, slab shape editing, grid changes, mass-face creation, parts.
- Architecture: model lines, multi-segment grids, radial arrays, wall joins, copy between views and documents.
- MEP: duct and pipe breaks, insulation, routing rules, zones, fabrication (`modify_mep`); circuits and panel slots (`manage_electrical`).
- Standards: fill patterns, colour fill schemes, phase filters, design options, object styles, dimensions, tags, legends.
- Views: polygon crops, sun and link display, schedule formatting, drafting views, detail sections.
- Types: layers, sweeps and regions of wall, floor, roof and ceiling types (`manage_types`).
- Families: the family editor (`edit_family`), type catalogs, new family from a template, reload and save.
- Documents: new and close document, units, energy settings, printing, export setups, SAT export, IFC options.
- Worksets (`manage_worksets`) and central model actions (`central_model`, off by default; each synchronization asks you in Revit).
- Links: linked models read and clashed element by element; IFC, image, PDF, point cloud and 3D links; project locations.
- `BIMPROXY_DATA_DIR` moves the data folder (settings, journal, aliases, logs). Without it nothing moves.

### Changed
- A Revit warning no longer cancels a write: it is listed in the answer; only an error rolls back (`onWarning: "rollback"` restores the old behaviour).
- Elements the AI created in the session do not count in the confirmation thresholds.
- At the Strict level, text filters that compare part of a text or its order are refused; at Protected they compare the aliased names.
- The add-in and the server speak protocol version 3: a 0.3 add-in and a 0.4 server refuse each other. The installer updates both.
- Write answers are shorter.
- Dependencies: ModelContextProtocol 2.4.0 to 2.4.1; test SDK 18.12.0 to 18.13.0.

### Fixed
- Profile walls are created, and a failing batch names the failing step instead of `internal_error`.
- A kept Revit warning no longer opens Revit's warning dialog.
- Refusals keep Revit's own message.
- Mirroring a door with its wall, a locked 3D view, `save_document` modes and parameters given by id: clear refusals.
- Renaming a plan view keeps its level name; renaming by find works on the name the AI sees.
- Two Revit instances writing the audit journal at once no longer break its chain.

### Security
- With "Approve in Revit" on (off by default), everything that needs a human goes to the card in the BIMproxy panel, whatever the tool.
- Each write response says how it was authorized (`authorization`).
- Text filters now run only on the text the AI sees (they could reveal a masked value piece by piece); refused at Strict.
- The approval of a script is bound to its `input`.
- Script modules are stored signed and checked before each run.
- An old add-in can no longer skip the active-document check (protocol version 3).
- A script can no longer turn on worksharing or the central model actions setting.
- Export failure messages are filtered like any other model text; logs no longer copy Revit's error messages.
- A folder you allow with write access can no longer contain BIMproxy's own data folder.
- More confirmations where a change could not be undone; framing systems are capped at 200 beams; four deleting tools are marked `destructive`.

## [0.3.0] - 2026-12-10

Revit 2027 is tested in Revit. Revit 2024, 2025 and 2026 are built and installed but not tested in Revit. Measured
gains below come from bench runs (`scripts/eval.ps1`, Claude Code, model claude-opus-5-5, privacy level Protected, one
Revit restart per task) unless the line says otherwise.

### Added
- The installer detects Windows Smart App Control (on) before changing anything and stops with an explanation, in English
  and French, instead of installing a program Windows would block (exit code 6). In evaluation mode it goes on and says
  so.
- `read_chain`, a core read tool (ADR 0030): the AI runs 1 to 10 read tools in one call and gets back only what it asked
  for (rows filtered, joined on ids, grouped, counted or totalled), not every intermediate list. BIMproxy reads every
  page itself, splits long id lists, and stops at 100 calls per chain. Each read is checked, anonymized, journaled and
  shown in the history like any other call; the result is built only from what the add-in already anonymized. If the
  model changes during the chain, nothing is returned (`model_changed_during_chain`) and the AI runs it again.
  A chain counts as one call in the circuit breaker; its own limits cap the reads it makes.
- `describe_tool` returns the schema of a tool's response on demand (`outputSchema: true`).
- Changes made from a read: `execute_batch` takes a `read` part and a `forEach` on an operation, so the AI changes the
  elements it found without copying their ids through the conversation. One undo, one confirmation, dry run as before.
  On one task (a comment on every empty wall of a model of 4,140 walls, 1,500 changes, 3 runs, all passed) the AI used on
  average 3,595 output tokens and 50 seconds.
- A short report on every write, `check`: after each change BIMproxy looks at what the write touched and at the walls
  within 1 m of it, and lists what looks wrong: a Revit warning, a duplicate, walls that overlap, a wall that stops
  just short of another wall, a wall a fraction of a degree off a grid, a room that is not enclosed or not placed, a door
  or window without a host, an element without a level. It informs; it never cancels a write and never asks for a
  confirmation. It examines at most 500 touched elements in 150 ms and lists at most 20 cases. On 13 modelling tasks
  (29 runs), the AI made 11.4 % fewer tool calls (14.87 to 13.18 per task) and used
  9.4 % fewer input tokens (328,644 to 297,877 per task); success was equal (24 of 24 runs of the 8 trap tasks and 4 of 5 runs of the other 5 tasks, before
  and after) and no run left an error in the model. The gain is fewer
  checking turns: the AI made no error in these runs for the check to catch.
- Pending changes (ADR 0032): the Revit window shows one line, "N AI changes", for what the AI changed and you have
  not accepted yet, with two buttons: **Keep** accepts them, **Undo all** reverts them in one step. `undo_action`
  accepts `scope: "pending"` for the same thing. Undo all is refused as a whole, with nothing changed, if an element
  was changed by someone else since, or if a change holds a deletion.
- Positions by reference (ADR 0033): in `create_wall`, `create_room`, `create_beam` and `place_instance`, a point can be
  the crossing of two grids, a place along a wall or grid, or the nearest point to a position, instead of numbers. The
  answer lists the points it resolved (`resolved`). A reference that does not resolve is refused (`reference_not_found`).
  A point given as `[x, y]` or as `{"x": ..., "y": ...}` is still accepted.
  On 8 modelling tasks, one pass: 23 % fewer tool calls (104 to 80) and 29 % fewer input tokens (2,285,268 to
  1,630,869); success equal (7 of 8) once the one run that failed was run again, and it passed twice.
- The model overview lists the grids (up to 40, with their ends) and, for walls, floors, ceilings, roofs, doors and
  windows, the 5 types most used. On the same 8 tasks, one pass: 20 % fewer tool calls (80 to 64) and 22 % fewer input
  tokens (1,630,869 to 1,267,676); success 7 of 8 against 6 of 8.
- Practice charter (ADR 0034): the project rules file can be version 2 and list the family and type names that are
  allowed (`allowedTypes`) and the view templates (`allowedViewTemplates`). The write check reports a type that a write
  created or changed outside the list (`off_charter`), and a duplicate or rename of a type outside the list asks for
  confirmation. `get_project_rules` says where each list comes from.
- On a workshared model, a write on an element that another user has borrowed is refused before anything changes, with
  the error `element_owned_by_other`.
- Documentation: a page of limits (`docs/limits.md`), a guide of good practice, and a table of what each tool can send
  to the AI and at which privacy level (`docs/data-by-tool.md`, `docs/data-transparency.md`).
- Benchmark that anyone can repeat: `scripts/eval.ps1` takes any MCP server (`-McpConfig`), writes a report header and an
  index of reports (`docs/bench.md`, ADR 0035).
- The privacy level (Protected, Strict or Open) is chosen in the BIMproxy window, in Settings, then Privacy, instead of by editing `settings.json`. Open asks for a confirmation, every change is written to the audit journal, and it applies at the next Revit start (ADR 0016).

### Changed
- Releases are built by GitHub Actions from the public repository. Code signing through SignPath Foundation is
  requested; until it is granted, releases are not signed. Policy: [docs/code-signing.md](docs/security/code-signing.md).
- Tool definitions in the tool list are shorter; the complete definition of any tool is given by `describe_tool`.
  Arguments that are rarely used are left out of the short definition and are still accepted. The size of the tool list
  fell from 39,989 to 35,743 characters (-10.6 %) when this was done. On 5 tasks, one pass, the first message of
  the conversation used 8.3 % fewer input tokens (109,474 to 100,429; tools loaded up front). Over the whole
  conversations of those 5 tasks the total was higher (448,731 to 626,456), because single runs took more turns;
  one pass cannot tell that apart from chance.
- A write answer lists at most 100 created, modified and deleted elements, and gives the total (`createdTotal`,
  `modifiedTotal`, `deletedTotal`). For 1,500 modified elements the list was about 111,000 characters and is about 7,400
  (estimate from a unit test).
- Real-world coordinates are no longer sent at the Protected and Strict levels: the shared coordinates of the project
  base point and the survey point are absent from `get_coordinates`, `set_coordinates`, `get_document_info` and
  `get_model_overview` (with a warning), and the `shared` coordinate frame is refused (`withheld_by_privacy`). They are
  sent at the Open level only. The angle to true north is kept. Tools that read them must handle an absent value.
  Those coordinate fields are now optional in the responses, and the tool schema version stays 1: tool names, arguments
  and the type of each field are unchanged, and only a response relaxes. The response schema given by `describe_tool`
  lists them as nullable but still as required; read an absent field as "not given at this level".
- A new folder you allow for exports gets the alias `folder`, `folder2`, and so on, instead of the name of the folder,
  unless the name is generic (exports, families, models, links...). Aliases you already saved are not changed.
- The "Done" pill and the setting "show the pill" are gone. The pill now shows what the AI is doing, what failed or
  was refused, and the pending changes. A settings file that still holds the old value loads without error.
- The add-in accepts 16 connections instead of 4, and closes the one idle the longest when a 17th client arrives.
- `set_parameters` states in its schema the limit it already had: 500 changes per call.
- An error for an argument of the wrong type names the argument, the expected type and the type received.
- `displayValue` of a parameter (`get_parameters`, `query_elements`, `list_sheets`) now has the data class of the
  parameter's value, free text: it is masked at the Strict level and known sensitive values in it are replaced at the
  Protected level, as for `value`. The display text of a number with its unit stays technical text. For a parameter that
  points to an element, the display text is the name of that element and takes its class: free text for a room, an area
  or a space, technical for a level, a type or any other element.

### Fixed
- A silent install (`/VERYSILENT`, as used by IT deployment or by an AI client running the setup) no longer restarts
  Claude Desktop. Only the click on the last screen of the setup restarts it.
- Every tool argument now has a type in the input schema. Parameter and filter values (`set_parameters`, `query_elements`
  and six other tools) were untyped, so a client could send them as text; they are now a string, number or boolean (or
  null, where it clears a value).
- The add-in stopped answering new clients after four connections had been opened and left idle. It now frees the slot
  of the one idle the longest.
- `find_duplicates` no longer fails on a model that has rooms.

### Security
- .NET dependencies updated to 10.0.16 (CVE-2026-128145).
- Real-world coordinates (shared coordinates and the survey point) were sent to the AI at every privacy level, and the
  change log of `set_coordinates` recorded their before and after values. Below the Open level they are no longer sent
  or recorded (see Changed).
- A last check on every answer at the Protected and Strict levels: if a text field that was not declared as model text
  holds a known project value (a client, a project name, a person), the value is replaced by its alias before the
  answer leaves the computer. A catch is logged locally by field name and alias, never the value, and fails the
  tests. Cost: building a large answer takes 6.7 % to 6.8 % longer (benchmark, 100 and 500 items).
- The alias of an allowed folder was sent in clear, and by default it was the name of the folder, which can be a client
  or a project. It is now treated as technical text: a known project value in it is replaced by its alias, and the
  default alias is neutral. The same was done for the parameter name in the errors of `apply_parameter_table` and the
  view type in the naming rules.
- The name of a room, an area or a space in `get_element` is now free text: an alias at the Protected level, masked at the
  Strict level. It was sent in clear and can hold a personal name.
- Correction: the documentation said that the Strict level has a list of allowed fields. It never had one. At the Strict
  level the only difference with Protected is that free text is masked, and a few filters on text are refused.

### Known limitations
- Windows Smart App Control, when on, blocks the unsigned BIMproxy: it cannot run until a signed version exists, or Smart
  App Control is turned off.
- Revit 2024, 2025 and 2026 are built but not tested in Revit. Only Revit 2027 was run.
- On a workshared model, a dry run borrows the elements it touches, and keeps them borrowed until you synchronize or
  relinquish. This was already so before 0.3.0 and is not fixed.
- The refusal of an element borrowed by another user (`element_owned_by_other`) is covered by unit tests only. No second
  user could be signed in on the test machine. Writes without a check of their own rely on Revit's refusal, which rolls
  the write back.
- The measures of the point references and of the model overview come from one pass of 8 tasks, not from the full gate
  of 31 runs. The measure of the shorter tool definitions comes from one pass of 5 tasks.
- Undo all and the pending count after Ctrl+Z, Ctrl+Y or a synchronization with central follow Revit's documentation and
  have not been checked in Revit. How many writes fit before Undo all is refused is not measured.
- Room numbers, sheet numbers and view names are technical text by design and are sent in clear.
- The practice charter does not check view templates yet: `allowedViewTemplates` is read, not enforced.
- The limit of 16 connections and the closing of the idle one are covered by tests outside Revit; they were not tried in
  Revit with 17 clients.
- The benchmark was not run in full for this release: the measures above come from bench runs
  (single passes on small sets of tasks), not from a new run of the whole task set.
- The release is not code-signed. Windows SmartScreen may warn about an unknown publisher (see docs/install.md).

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

[Unreleased]: https://github.com/bimproxy/bimproxy-mcp/compare/v0.4.0...HEAD
[0.4.0]: https://github.com/bimproxy/bimproxy-mcp/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/bimproxy/bimproxy-mcp/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/bimproxy/bimproxy-mcp/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/bimproxy/bimproxy-mcp/releases/tag/v0.1.0
