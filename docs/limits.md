# BIMproxy limits

This page says what BIMproxy does not do, does not see or does not guarantee. It describes the content of this repository.
Sources are in a comment under each section. Version française : [limits.fr.md](fr/limits.md).

## Revit versions
- Only Revit 2027 is tested in Revit.
- Revit 2024, 2025 and 2026 are built and installed, but have never been run in Revit. Work on a copy.
- Revit 2022 and 2023 are not supported.
<!-- source: README.md (Support), docs/install.md (Supported), docs/adr/0001-target-frameworks.md -->

## What Revit can do that BIMproxy cannot yet
BIMproxy covers 97.0 % of what the Revit API allows, counted by capability ([docs/reference/revit-coverage.md](reference/revit-coverage.md)).
Not available yet (the test in Revit did not pass, unless said otherwise):
- Point, line and area loads, and the properties of analytical members and panels.
- DGN links and imports.
- Choosing the type of a spot elevation or spot coordinate.
- Creating a legend or a guide grid: the Revit API creates neither.
<!-- source: docs/reference/revit-coverage.md (Summary) -->

## AI clients
- Claude Desktop and Claude Code are tested.
- "Any MCP client should work" means: a client that starts a local stdio server. This has not been tested and is not
  guaranteed.
- The measures of the benchmark in this repository are made with Claude Code.
<!-- source: README.md (Support), docs/adr/0024-ai-evaluations.md -->

## What the AI still sees
At the Protected level (the default level), BIMproxy greatly reduces the exposure of the data. It does not remove it.
- **Geometry and the organization of the building** stay visible: shape, levels, positions, quantities.
- **Technical names** (levels, views, types, families) are sent in clear. Only known sensitive values inside them are
  replaced by an alias. A project name that is not in Project Information is not known.
- **Free text** (comments, text parameters) goes through detectors. At the Protected level, they replace what they
  recognize. At the Strict level, all free text is masked. Detection is never perfect: a surname alone, a first name missing
  from the list and a company without a legal form are not detected.
- **Measure**: on a corpus of texts invented by the project, at the Protected level, with no value known in advance, recall
  is 100 % for e-mails, phone numbers, IBANs and addresses, about 99 % for people and about 89 % for companies, and no
  architecture text is changed. Real models will do worse.
- **What you type yourself** to the AI is not filtered.
- **What the AI client does with the data** is outside BIMproxy: the client sends it to its provider under its own policy.
- **Filters on text** (`eq`, and `contains` at the Protected level) let the AI test a value it guesses. This confirms a
  guess; it does not reveal a value.
- **Real-world coordinates** (shared coordinates, survey point) are returned only at the Open level. At the Protected and
  Strict levels they are absent and the `shared` frame is refused. There is no reveal by the user in this version. The angle
  to true north is kept. Exports written to disk keep their coordinates.
- **Images of views**: before export, annotations, text, tags, title blocks, images and imported CAD are hidden, then a local
  text recognition covers the sensitive lines. It does not remove text drawn as geometry (extruded letters, lines) or a
  picture that was not imported, and it misses unusual fonts and tiny or curved text. Linked models stay visible. The
  drawing of the building is always visible. At the Open level, nothing is masked.
- **The level** is chosen in the BIMproxy window, in Settings, then Privacy: Protected (the default), Strict or Open. A change
  applies when Revit starts again, and the window says which level runs now. Open asks for a confirmation first. The AI
  has no way to change the level.
<!-- source: docs/adr/0016-anonymization.md (section 3, amendments 2026-11-30, 2026-12-01, 2026-12-07, 2026-12-09), docs/security/threat-model.md
(I2, residual risks), docs/adr/0018-coordinate-frames.md (amendment 2026-12-07), docs/adr/0019-vision.md, SECURITY.md (scope),
src/BIMproxy.Core/Settings/BimproxySettings.cs, docs/reference/data-by-tool.md -->

## After a write
Every write response carries a short report, `check`, on what the write touched.
- The report informs. It never cancels a write, never turns it into an error and never asks for a confirmation.
- It examines the touched elements and their close neighbours (1 m), not the whole model. `qa_check` checks the whole model, on demand.
- It applies nine rules: Revit warning, duplicate, overlapping walls, a wall that stops near another one, a wall almost
  parallel to a grid, a room that is not enclosed, a room that is not placed, a door or window without a host, an element without a level.
- It does not look at curved walls, heights and attachments, clashes between disciplines, or required names and parameters.
- The thresholds are fixed: a wall 1 mm to 0.50 m from another one, a deviation from the grid of 0.01 to 1.0 degree. There is no setting.
- Above 500 touched elements, it examines 500 and says so. Its time budget is 150 ms and it shows at most 20 cases.
  Measure: reading 500 touched walls and their neighbours takes about 24 ms, on a test model of 4,140 walls, Revit 2027, Debug build.
- A wall left short on purpose is reported anyway. So are two walls that overlap on purpose (finishes).
- In Revit 2027, a duplicate or an open room most often arrives as a Revit warning, with Revit's own text.
- A report with no issue does not prove that the design is right.
- There is no report for a write that only touches views or sheets, nor for a script in read mode.
- With a practice charter (version 2 of the rules file), the `off_charter` check only looks at the types created or changed
  by the write, not at off-charter types already in the model. `allowedViewTemplates` is read, never checked.
- On a workshared model, a dry run borrows the elements it touches until the next synchronize or relinquish.
<!-- source: docs/adr/0031-post-write-verification.md (sections 1 to 5, "Verified in Revit 2027"), docs/adr/0034-practice-profile.md, src/BIMproxy.Core/Verification/VerificationTolerances.cs -->

## Undo
- A deletion cannot be undone from BIMproxy. Use Ctrl+Z in Revit.
- Undoing an action is refused (`undo_conflict`) if an element it touched has changed since, if the action is already
  undone, if the document was closed and opened again, or if the change history is no longer available in this Revit session.
- When an undo from the history fails, the window says: "This action can no longer be undone from BIMproxy." Ctrl+Z is
  still possible in Revit.
- Undo records stay on this computer and are purged with the journal, after 90 days.
- **Undo all** undoes in one step the AI changes you have not kept (**Keep** accepts them). It is refused as a whole, with
  nothing changed, if an action holds a deletion, has no undo record, or if an element was changed since by something other
  than these actions. The list exists only for the open document: it disappears when the document or Revit is closed. A
  synchronization with central empties it: the changes are then published, and BIMproxy cannot prevent that. A write that runs
  without a transaction group does not enter it. Revit's change log is bounded: on a long session, Undo all may be refused
  (the number of writes that fit was not measured).
<!-- source: docs/adr/0008-undo-strategy.md, docs/adr/0032-pending-changes.md, src/BIMproxy.Core/Writes/UndoRecord.cs (UndoConflictEvaluator), Strings.resx (History_UndoFailed), docs/data-transparency.md -->

## Approval in Revit
- "Approve in Revit" is on for new installs (since 0.4.1): a card that only you can click appears in Revit before the AI
  deletes anything it did not create, before a large change and before a script. The privacy level does not change this.
- In Settings, "Your approval", you can ask for a card on every change, or only above the limits (then always for existing
  views, sheets, levels, families and the purge).
- When you turn it off, only what is above the limits is confirmed, through your AI client: it asks you itself when it
  supports MCP elicitation, otherwise the AI asks you in the conversation, and nothing stops it from answering alone.
- Deleting what the AI created in the session (a level with its views included) runs without a card or confirmation, as
  long as nothing else goes with it; it is journaled and undoable.
- Each write response says how it was authorized (`authorization`: direct, approved in Revit, confirmed in the chat, own
  elements), so the assistant can report it as it was.
- An upgrade keeps your settings. An unanswered card is declined after 2 minutes.
<!-- source: docs/adr/0007-permissions-thresholds.md (amendment 0.4.1), src/BIMproxy.Core/Writes/ApprovalMode.cs, src/BIMproxy.Core/Writes/WritePolicy.cs -->

## Working with others (shared model)
- Reload latest, relinquish and synchronize with central exist in one tool, `central_model` (ADR 0038). Reload latest only
  updates the local copy and asks the usual confirmation. Relinquish (only what the user owns and has not changed) and
  synchronize are refused unless the user turned on "Synchronize with central" in the settings (off by default). A synchronization
  publishes to the whole team and BIMproxy cannot undo it: every call needs the user's approval in the BIMproxy window (the AI's
  `confirm` is not enough) and a comment. It is never offered inside a batch, a chain or a script, and never retried by itself.
  BIMproxy never borrows an element on purpose. Revit itself borrows an element when a change is made to it.
- Before a write, on a workshared model, it reads the status of each element about to change (Revit's local cache: no
  round trip to central). If another user has borrowed one, or if the central model holds a newer version of it, the whole
  write is refused with the `element_owned_by_other` error: nothing is changed and no undo record is saved. The error
  lists the element ids (20 at most) and gives the owner's name as an alias at the Protected and Strict levels. Ask the owner
  to synchronize and relinquish, or reload the latest version, then retry.
- The local status can be out of date. If Revit refuses the write itself because an element belongs to someone else or needs
  a reload, the write is rolled back as a whole and the same error is returned, with the ids Revit gives and no owner name.
- The check runs on the elements that the write records for Undo. Some writes reach an element another way (most
  deletions and type changes): for those only Revit's own refusal applies. A refusal that is not about ownership or a reload
  stays a `revit_failure` error.
- On a model that is not workshared, the check does nothing and makes no worksharing call.
- Worksharing can be enabled with `save_document` mode `enable_worksharing`: it saves the model as a central model under a new
  name and cannot be undone. It is refused unless "Synchronize with central" is on, and each call needs the user's approval in the
  BIMproxy window (the AI's `confirm` is not enough); never inside a batch. A cloud model cannot be opened or saved by BIMproxy: Revit lists no cloud project to an add-in, a
  cloud model is opened from its project and model ids, which BIMproxy has no source for, and the file header that tells whether
  it is workshared (needed to refuse an attachment to the central model) cannot be read before opening.
- A dry run on a workshared model borrows the elements it touches, and keeps them until the next synchronize or relinquish
  (see "After a write" above). This is Revit's behaviour, not a result of the check: rolling a change back does not give an element
  up, and the Revit 2027 API has no way to relinquish only some elements. A colleague is blocked on those elements meanwhile.
- No test model is shared: the refusal because of another user is tested by unit tests only, not in Revit. The checks
  with a single user (no false refusal, a refused write leaves the element free) were run in Revit 2027.
<!-- source: docs/contributing/write-failures.md (section "Worksharing"), src/BIMproxy.Core/Writes/ElementOwnership.cs, src/BIMproxy.Revit/Tools/WriteContext.cs (EnsureEditable, WorksharingCheck) -->

## Positions given by reference
- A curved grid does not serve as a position reference. The crossing of two grids is computed on their extended lines: a
  grid drawn too short to reach the crossing still gives a point.
- A reference that does not resolve is refused (`reference_not_found`); `near` snaps only within 0.3 m.
- References work in five fields of four tools (`create_wall`, `create_room`, `create_beam`, `place_instance`); other tools take
  coordinates. A point may still be given as `[x, y]` or `{"x": ..., "y": ...}`, in metres in the project frame.
<!-- source: docs/adr/0033-geometric-references.md -->

## Size and time
- Calls go one at a time through a single queue, in slices of 250 ms. If Revit is not free (dialog, running command), the
  call is abandoned after 15 s (`revit_busy`).
- A write response lists at most 100 created, modified and deleted elements, with the total. `set_parameters` accepts 500
  changes per call. Before and after values are limited to 200.
- The default confirmation thresholds are 20 deletions and 200 modifications. You change them in Settings, "Your approval".
- A `read_chain` makes at most 10 steps, 100 inner calls and 20,000 items per step.
- The local pipe accepts 16 connections and 32 requests in flight. An image is 256 to 2048 px wide.
- The largest test model has 4,140 walls, 1,200 doors and 600 rooms on 12 levels. Beyond that, nothing is measured.
<!-- source: docs/adr/0005-revit-execution-queue.md, docs/adr/0031 (section 7), WriteResult.cs (MaxListed), docs/security/threat-model.md (D2, D3), WriteThresholds.cs, Strings.resx (Settings_ApprovalSection), tests/models/README.md -->

## Installation
- This version is not code-signed. Windows SmartScreen may show "unknown publisher", and Revit asks once whether to load
  the add-in: **Always load**.
- Windows Smart App Control, when on, blocks this unsigned version, even without the Internet mark: the installer
  detects it, changes nothing and stops (exit code 6). Wait for a signed version, or turn Smart App Control off (your
  choice: it lowers a Windows protection).
- There is no MSI file. The setup is per user, for Windows 10 and 11.
- With Claude Desktop installed as a packaged app (MSIX), installing from its Code tab ends with exit code 4.
<!-- source: docs/install.md -->

## What BIMproxy is not
- It is not a regulatory check. No tool checks a building code; `qa_check` checks your project rules.
- It sends no telemetry. Nobody is told when something goes wrong on your computer, unless you report it. Only the update
  notice, which you turn on yourself, uses the network.
- Expert mode runs C# scripts written by the AI, with the rights of Revit. It is off by default. It is not a sandbox: a
  script sees the real names and can send them to the AI.
- The audit journal helps to detect a change. It does not prevent one: a program run by the same Windows user can erase the
  latest lines.
- The `files` and `approvalMode` sections of `settings.json` are not signed. A program run by the same user can change them.
- An AI steered by text in the model can still act below the thresholds. Thresholds, confirmations and undo reduce the
  risk; they do not remove it.
- For a very sensitive project, use a local AI.
<!-- source: docs/security/threat-model.md (T1, T2, E2, E4, I1, I5, residual risks), docs/adr/0027-expert-mode.md, docs/adr/0029-update-notice.md, docs/reference/tools/ (qa toolset), Strings.resx (Settings_ExpertWarningBody) -->
