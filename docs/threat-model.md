# BIMproxy threat model (v1, 2026-11-26)

Method: STRIDE on the data flows below. Updated by every security-sensitive change.

## Assets
1. The Revit model (integrity: no unwanted change; confidentiality: no data leaves the machine except to the MCP client).
2. The user's trust in what happened (audit journal integrity, transparency).
3. Revit availability (no freeze, no crash, no blocking dialog).

## Trust boundaries and data flows
```
[AI provider / LLM]  <-- network, owned by the MCP client, outside BIMproxy -->  [MCP client]
[MCP client] --stdio--> [BIMproxy.Server]  (same user, launched by the client)
[BIMproxy.Server] --named pipe + token--> [BIMproxy add-in in Revit]  (boundary B1: process, same user)
[Revit model content] --> [add-in] --> response --> AI   (boundary B2: untrusted content flows to an AI)
```
The Windows user account is the trust boundary: code running as the same user is trusted (it could already drive
Revit or read the model files).

## STRIDE

| # | Threat | Where | Mitigation | Status |
|---|---|---|---|---|
| S1 | Another local user or a remote machine connects to the pipe | B1 | Pipe ACL current user only, NETWORK denied, created atomically; token 256-bit in a user-only session file; constant-time compare | Done, tested (`PipeSecurityTests`: the ACL allows the current user only and denies NETWORK; token comparison) |
| S2 | A process squats the pipe name before Revit | B1 | Random 96-bit pipe suffix; client `CurrentUserOnly` verifies the owner (token default owner: the user, or Administrators when elevated; Revit and the MCP client must run at the same elevation level) | Done. A second server cannot take a served name (tested). The foreign-owner refusal needs a pipe owned by another account: the test builds one when the account may (elevated runner) and skips otherwise |
| S3 | Stale session file reused after PID reuse | B1 | Process start time checked; stale files deleted | Done, tested |
| T1 | Accidental or casual tampering with the audit journal | journal | Append-only SQLite triggers and a SHA-256 hash chain; the whole chain is verified at every start, off the Revit startup thread, and the result (intact, broken at sequence N, unreadable) is available to the status and the log; the audit folder is restricted to its owner (protected ACL); retention purge (default 90 days, newest entry always kept) stores a checkpoint of the last removed hash, so the remaining chain still verifies, and refuses to purge when the removed part does not verify. **A tamper-evidence aid, not a tamper-proof log**: the chain detects the edit, deletion or reordering of a record in the middle of the journal, but a user or a program running as the same Windows user can drop the newest records (nothing anchors the head hash outside the file) or rebuild the whole chain. | Done, tested; head hash not anchored (accepted) |
| T2 | Prompt injection through model content (e.g. a level named "ignore previous instructions...") makes the AI act against the user | B2 | Model text is never interpreted by BIMproxy; returned only as `ModelText` in structured fields listed in `untrustedFields`; truncated; server instructions and descriptions tell the AI it is data; thresholds, confirmations and undo limit the impact of a manipulated AI | Done for reads and writes. **Reduces the risk, does not eliminate it.** |
| R1 | User cannot tell what the AI did | journal/UI | Every call journaled with exact arguments and exact response; activity window | Done: persisted in the SQLite journal (owner-only folder, 90-day retention with checkpoint) and shown in the history; falls back to memory with a log line when the file cannot be opened |
| I1 | Data exfiltration by BIMproxy | all | Zero outbound network by design except the opt-in update notice (I5); no telemetry; logs without model data; a repository rule test allows network code in one file only | Done, tested (`RepositoryRulesTests`) |
| I5 | The update notice leaks data, is steered by the AI or by a forged answer (ADR 0029) | add-in | Off unless the user turns it on (setup box unchecked, settings switch); administrator policy `UpdateNotice`=0 keeps it off; only the add-in requests, never the server, so no tool or AI input can start or shape a request; one fixed HTTPS GET to api.github.com, `User-Agent: BIMproxy`, no cookie, no credentials to GitHub, no redirect followed, 10 s timeout, once a day; answer capped (256 KiB, depth 16), only `tag_name`/`draft`/`prerelease` read, strict `vX.Y.Z`; the link opened is a constant plus the validated version; nothing is downloaded or run | Done, tested (`UpdateNoticeTests`, `RepositoryRulesTests`); GitHub sees the IP address and the time (stated to the user) |
| I2 | Sensitive data (client, project, people, addresses, paths, free texts) sent to the AI | B2 | Anonymization on by default (ADR 0016): single egress filter enforced by tests, data class on every model text, typed stable aliases propagated everywhere, fail-closed masks, Strict level; DPAPI alias table, detectors, dictionaries, blocking canary leak test, image OCR check | Done |
| I4 | Model text leaks through a path that bypasses anonymization (new tool, error, log) | all | `ModelText` cannot be serialized outside the egress filter (throws); architecture test forbids building MCP content elsewhere; `ToString()` never returns the value | Done, tested |
| I3 | Token leaked in logs or errors | B1 | Token never logged; errors never echo it | Done (review rule) |
| D1 | Oversized / malformed / deeply nested messages exhaust memory or crash | B1 | Length checked before allocation (16 MiB), MaxDepth 32, strict schema, 8-protocol-error connection limit, property-based fuzz tests (including multi-frame bursts) | Done, tested |
| D2 | Slow or silent clients hold connections | B1 | 5 s handshake timeout, 4 connections max, 32 in-flight requests, decoupled serialized writer with 5 s write timeout and bounded queue (128), 64 KiB pipe buffers | Done, tested (`PipeHostDoSTests`; `PipeSecurityTests`: the 33rd in-flight request is refused, the first 32 finish) |
| D3 | Revit frozen by BIMproxy | add-in | Single queue, 250 ms slices, queue wait timeout, no blocking wait; light startup | Done |
| D4 | AI loops on failing calls | server | Circuit breaker: identical calls, consecutive failures, calls per minute, and A, B, A, B cycles of successful writes; `describe_capabilities` and `describe_tool` are exempt | Done, tested (`CircuitBreakerTests`) |
| E1 | Mass unwanted changes | writes | Risk levels, annotations, thresholds, elicitation / `confirm`, dry run, TransactionGroup, undo | Done |
| E2 | Arbitrary code execution through `execute_csharp` (expert mode, ADR 0027) | script | Off by default; only the user turns it on, in the panel, after a warning (no tool, no AI can: `UpdateExpert` has three callers, a repository rule test keeps it so); "Ask each time" shows the purpose and, on demand, the full code on the non-blocking approval card of the BIMproxy window (a click of the user issues the single-use grant); "Trust" ends when Revit closes; compiled in the server (Roslyn never loads in Revit) against the user's own Revit API; static checks refuse files, network, programs, native and dynamic code and anything that reaches BIMproxy, unless the user lifted the matching sub-option; the add-in runs only what the server sealed (HMAC with the pipe token over code, assembly, mode, permissions), so the code shown is the code that runs and an AI cannot send its own assembly (also never a step of `execute_batch`); one `TransactionGroup` (one undo entry, `read` mode always rolled back); time limit with rollback; full code, purpose, approval and duration in the journal. **Not a sandbox**: the Revit API itself can change or delete anything, see the list in ADR 0027. | Done, integration tests written |
| E4 | A script reads real data and the AI sees it | B2 | The user is warned when turning scripts on (a script sees real data; results are anonymized, not the script); every leaf string of the returned object and every log line is filtered as FreeText by the egress filter BEFORE serialization (Strict masks every string and keeps numbers), the JSON is a `ModelText` listed in `untrustedFields`, exception messages are FreeText with local paths masked; the script receives only a plain map of the aliases written in its own string literals, never an object of BIMproxy; the allow-list (ADR 0027 §3) refuses reflection, delegates' targets, threads and windows in strict; before and after every run the add-in compares the user's settings and approvals and restores them (journal `script_tamper`); the `expert` section is signed (DPAPI user key), an unsigned section is Off; the user's approval is bound to the SHA-256 of the sealed code | Done; **"Start programs" = full trust, no guarantee** (no check runs); residual: transformed values are not recognized as sensitive; a same-user script with file access can sign settings |
| E6 | A script outlives its call or reaches files, settings or the network through the Revit API (second review) | script | Strict allow-list also refuses persistence (registries, triggers, updaters, destructors, static constructors, base classes other than Revit callbacks), the file/link/print/cloud/settings members of the Revit application (member allow-list), file-like settable properties, instance `TaskDialog`, regexes without timeout, temp-file and full-path helpers, invisible and bidi characters; read mode verifies the rollback and write mode the commit; the result is read inside the guarded block; signed settings use length-prefixed fields and refuse to turn on when the key cannot be written | Done; "Start programs" = no guarantee |
| E5 | Revit dialogs answered against the user's will | add-in | Dialogs are never answered by default (`revit_dialog_open`); only a rule written by the user in the panel, or, if the user chose "As the AI decides", answers the AI registered with `set_dialog_answers` for its next call only; the AI cannot choose that mode; every automatic answer is journaled with the dialog text anonymized; a dialog that matches nothing keeps the safe default | Done |
| E3 | Loading BIMproxy breaks other add-ins or vice versa | add-in | Isolated load context (ADR 0010) | Done (Revit 2025+) |

## Residual risks (accepted)
- Expert mode (ADR 0027) is a choice of the user, not a defence: once scripts are on, the static checks are a guard rail
  and not a sandbox. What they cannot stop: names built at run time and reflection (with "start programs", a script can
  reach anything in the process); the Revit API itself (delete, purge, change worksets, post Revit commands); a script
  that never returns (Revit stays busy; the time limit only rolls back after it returns); a transaction left open; leaks
  of transformed values to the AI. The answer to these is the user's approval, the single undo entry, the journal, and
  leaving "Off" when scripts are not needed.
- Overwriting an existing file: `confirm: true` set by the AI is what authorizes the replacement of an existing file in a folder the user chose in the settings. When the approval mode is off, no click of the user is required for that overwrite. Accepted for 0.1: files are only written in the folders the user allowed, and every call is journaled. Planned: require the user's approval in Revit for every overwrite, whatever the approval mode.
- The `files` and `approvalMode` sections of `settings.json` are not signed; only the `expert` section is (DPAPI user key). A program running as the same Windows user can edit them (for example add an allowed folder or turn the approval mode off). Accepted: such a program can already read and write everything the user can, including the model files. Signing these sections is planned.
- The audit journal stores the arguments and responses exactly as exchanged with the AI, so with aliases and not real values (the document title is stored as its alias). It stays on the PC in a folder restricted to the user, is purged after 90 days, and is deleted by the uninstaller on request.
- Same-user malware can read the session token and drive BIMproxy: same as driving Revit directly.
- A manipulated AI can still perform changes below the thresholds; they are journaled and undoable.
- The MCP client and the AI provider are outside BIMproxy's control: what the client does with responses is its policy.
- Anonymization limits: geometry (shape and organization of the building) stays visible; BIMproxy does not control what
  the user types to the AI; automatic detection of free text is never perfect (Strict level and dictionaries reduce the
  risk). For very sensitive projects, use a local AI. Barriers (ADR 0016): people and files of sheets, revisions,
  worksharing and links are harvested as known values; pattern detectors cover e-mail, phone, IBAN, address, companies by
  legal form, and people by honorific, first name list and context words. Measured on the red-team corpus at Protected
  with nothing known in advance: recall 100 % for e-mail, phone, IBAN and address, about 99 % for people, about 89 % for
  companies, 0 % of clean architecture strings changed (the corpus is written by the project itself: real models will do worse).
  Not detected: a surname alone without context word, a first name missing from the list, a company without legal form
  (`Atelier Joly`), a project name that is not in Project Information.
- Images (vision tools, ADR 0019): masking cannot remove text drawn as ordinary geometry (extruded letters, symbolic lines)
  or non-imported pictures; generic models whose family has model text are hidden, but a family inside another family is
  not opened. The local OCR is the second barrier: it reads each image at its own scale, upscaled and rotated by 90 and 270
  degrees, and still misses unusual fonts and tiny, curved or overlapping text. The drawing itself (shape of the building)
  is always visible. Linked models stay visible in captures (coordination needs them) and their families are not opened:
  model text drawn inside a linked family is stopped only by the OCR barrier.
- Query oracle (ADR 0016): a filter on a text parameter lets the AI test guesses against values it cannot read. Strict
  refuses `contains` and `startsWith` (character-by-character recovery); `eq` with a complete guessed value, and every
  filter at Protected, remain possible and only confirm a guess the AI already made.
