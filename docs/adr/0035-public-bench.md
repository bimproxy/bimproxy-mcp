# ADR 0035: public bench: protocol, levels and comparison rules

Status: accepted (2026-12-08). Extends ADR 0024 (AI evaluations, bench v2). Written with the public bench of
`docs/bench.md`, `scripts/eval.ps1 -McpConfig` and `scripts/eval.ps1 -Index`.

## Context
The bench of ADR 0024 measures what an AI does with BIMproxy: success on a task, tool calls, tokens, errors left in the
model, leaks. Until now it could be run only by someone who knew the project, and its numbers sat in report folders that
nobody outside could read. Two questions follow. Who is measured, and how may a reader trust a number or compare two?

A bench that anyone can repeat is worth more than a table we publish: a reader who doubts a number can reproduce it, and
a reader who runs another MCP configuration can use the same instrument. A bench that compares carelessly is worth
less than none: a gain claimed on one run, on a task that never failed, or between two different AI models is noise.

## Decision

### 1. Who is measured
The repository publishes numbers for BIMproxy only. The runner accepts any MCP client configuration (`-McpConfig`) so
that a measurement can be repeated and extended by anyone. What they measure with it is theirs: the repository neither
collects nor publishes it, and it never runs another server itself.

### 2. BIMproxy is the instrument
Whatever tools the AI is given, BIMproxy measures the run, at the Protected privacy level: it opens the copy of the
model, evaluates the checks of the task, counts the errors left in the model (`qa_check` before and after) and scans
every tool result and the final answer for the canaries of the model. The leak scan is therefore valid for any server.

Limit, stated as such: the checks and the three task fields `approve`, `expert` and `folders` use Debug-only methods of
the BIMproxy add-in. A run needs the BIMproxy Debug add-in loaded in the Revit under test, so a third party builds from
source; the bench does not run on the installed release. The three fields configure BIMproxy only, never another server.

### 3. Three levels (from ADR 0024)
- **smoke**: the few tasks of `evals/levels.json`, 1 pass. A quick check that nothing broke; it proves no gain.
- **gate**: the tasks a change is judged on (`-Task`), 3 passes by default. The level that supports a claim.
- **full**: every task, 3 passes. The most expensive; run before a release, not on every change.

### 4. What makes two reports comparable
Same task files and test models (the same commit, or files unchanged between the two commits), same AI model, same AI
client version, same tool loading mode, same Revit version, same MCP configuration except for the thing that is
compared. If one of these differs, the reports may be shown side by side but no gain is claimed.

### 5. Success first
Costs are compared only at equal or better success, and with zero leak on both sides. A cheaper run that fails more is
not an improvement, and a leak disqualifies the report whatever else it shows.

### 6. Passes and spread
A claim needs at least 3 passes on each side. Every published number is a mean with its minimum and maximum and the
number of runs. A difference smaller than the spread of either side is written "no measurable difference". A report
with fewer than 3 passes may be published as a measurement; it supports no claim.

### 7. Saturated tasks
A task that already passes every pass before a change can only show a change of cost, never a gain of quality. This
happened: on 2026-12-08 the trap tasks left no error in the baseline, so the gate of the write check was redefined on
cost at equal success. A claim about quality needs a task that fails before the change.

### 8. Evidence
A published number comes from a report folder written by `-Label` (`evals/reports/<date>-<label>-<commit>/`) that nobody
edited; `docs/bench.md` publishes the numbers. A new measurement is a new folder. Transcripts are never committed: they may hold aliased model data. The list of
reports, with their main numbers, is generated (`.\scripts\eval.ps1 -Index`) and never typed. The report of a custom
configuration run is never written to `evals/reports`: `-Label` is refused with `-McpConfig`, so that this folder holds
BIMproxy's numbers only.

### 9. Cost
The cost in a report is the figure the AI client reports for the run. It is an order of magnitude for a reader, not a
price: it depends on the account, the plan, caching and the client version.

## Report header
Every report written after this ADR carries three more fields: `MCP servers` (`bimproxy (default)`, or the server names
of the configuration followed by `custom configuration` and the first 12 hexadecimal characters of the SHA-256 of the
file; the content of the file is never copied), `Revit` (the version of the session of the run) and `Measured by` (the
BIMproxy server version). Older reports do not have them and are not rewritten.

## Rejected options
- **A ranking of servers.** It would put numbers on third-party projects, which the repository does not do, and a ranking
  made by one party invites a dispute about the setup. Anyone may publish their own comparison with their own numbers.
- **The bench in continuous integration.** It costs a subscription's quota on every run and needs Revit.
- **A scripted fake AI.** It measures nothing about tool descriptions, which is the point of the bench (ADR 0024).

## Consequences
- `scripts/eval.ps1` gains `-McpConfig <path>` and `-Index`; the report header gains three fields.
- `docs/bench.md` is the public page; `evals/README.md` follows the same rules of writing.
- The numbers of `docs/bench.md` are read from unedited reports, and its table says which of them support a claim.
