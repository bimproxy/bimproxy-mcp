# AI evaluations

The task suite behind [the bench](../docs/bench.md). Tasks are written in natural language (in French), each with checks that BIMproxy verifies
automatically on the model after the task. Each task runs on a fresh copy of its test model, through
headless Claude Code whose only tools are those of the MCP server under test (BIMproxy's own by default), in the
Protected privacy level.

The public page [`docs/bench.md`](../docs/bench.md) explains the bench to a new reader, step by step, and publishes
the numbers; this file is the reference for the script and the task format. The rules for comparing two reports are
in [ADR 0035](../docs/adr/0035-public-bench.md).

## Run
- `.\scripts\eval.ps1`: validation without AI. Opens each test model once and measures every check on the untouched
  model. Nothing is sent to an AI.
- `.\scripts\eval.ps1 -Run -Task 01-*`: one task with Claude (uses your own Claude account and quota).
- `-Task` is a PowerShell wildcard on the file name: `*`, `?` and ranges (`'6[5-7]-plateau-*'`).
- A run holds Revit from its first task to its last (`revit.hold`, released at the end or when the process dies): no other worktree can take it between two tasks. The script never saves or closes a Revit that another worktree started.
- `.\scripts\eval.ps1 -Run`: every task (one Revit restart per task plus the AI time; it uses your quota, so run it deliberately).
- Claude Code is found on the PATH, in the Claude desktop app's data folder, or through `BIMPROXY_CLAUDE_EXE`. The
  server is the deployed development server (`.\scripts\deploy.ps1`).

Results go to `evals/results/<timestamp>/` (not committed): `report.md`, `report.json`, and one transcript per run.
Compare two reports to compare two versions.

## Measures, levels, reports
A run with AI uses your own Claude account and quota: run it deliberately (the levels below say how much).

| Parameter | Meaning |
|---|---|
| `-Level smoke` | the tasks of `evals/levels.json` (`smoke`), 1 pass. Cheapest: a handful of runs, a few USD. |
| `-Level school` | the ten step tasks of the school extension and the whole-brief task (`evals/levels.json`, `school`: 110 to 119 and 130), 1 pass unless `-Passes` says otherwise. The release gate runs it with `-Passes 2`. |
| `-Level gate -Task <pattern>` | the tasks that a change is judged on, 3 passes unless `-Passes` says otherwise. |
| `-Level full` | every task, 3 passes unless `-Passes` says otherwise. The most expensive level. |
| `-Passes <n>` | n runs per task, each from a fresh working copy. Report: successes `k/n`, mean (min-max) of each number. |
| `-ToolLoading deferred\|eager` | `deferred` (default, as before): tool definitions loaded on demand through ToolSearch. `eager`: every BIMproxy tool definition in the context from the first turn (`ENABLE_TOOL_SEARCH=false` in the client's environment). The mode is written in the report header. |
| `-McpConfig <path>` | an MCP client configuration (JSON with `mcpServers`) to give the AI instead of BIMproxy's own server. BIMproxy still opens the model, checks it and scans for leaks. See below. |
| `-Index` | no Revit, no server, no AI: writes `evals/reports/INDEX.md`, the list of the reports in that folder, from their `report.json` files. |
| `-Label <text>` | with `-Run`: also writes `evals/reports/<yyyy-MM-dd>-<label>-<commit>/report.md` and `report.json` (no transcript), to keep. The script never runs `git add` or `git commit`. |
| `-SelfTest` | no Revit, no server, no AI, a few seconds: runs the stream parser, the first-turn measure, the leak scan, the aggregation, the arguments given to the AI client, the refusals of `-McpConfig` and the report index on `evals/fixtures` and compares with the expected values stored next to them. Exit code 1 on any difference. Run it after every change of `eval.ps1`. |

Before it starts the AI the script prints the level and the number of runs (tasks x passes). Costs are **measured, not
promised**: a pass of the S series (large-model evaluations `50-` to `56-`) costs a few USD (measured costs are in
`docs/bench.md`), so `-Level full` with 3 passes is a multiple of that, and `-Level smoke` is a fraction. The report ends with the sum of
the costs of the runs it made.

The counts of the run (`InternalErrors`, `ConfirmationRequired`, `VerifiedSteps`) are in every report, whether the task gates them or not.

New numbers in every report (columns of `report.md`, fields of `report.json`):
- **First-turn input**: `input_tokens + cache_creation_input_tokens + cache_read_input_tokens` of the first `assistant`
  event: the fixed cost of a turn (system prompt, tool definitions, user prompt).
- **New issues** and **Resolved issues**: `qa_check` `summary` before and after the AI, per rule. New issues
  (`introduced`) are the issues that exist after and not before (the positive changes, never negative); resolved are the
  reverse. They never cancel each other, so an AI that fixes an old problem cannot hide a new one. The per-rule change
  is in `report.json`. The two `qa_check` calls are made by the script, not by the AI, and are not counted in tool
  calls, turns or tokens. A task may set `maxNewIssues` (integer): it fails if the introduced number is greater.
- **Leaks**: after each run the text of every tool result and the final answer are scanned for the canaries of the
  task's model, ignoring case and accents. A hit fails the task with `leak: <index>` in "Failed checks" (the index in
  the canary file, starting at 0; the value is never printed).

### Canary files
`tests/models/<ModelName>.canaries.json` is a JSON array of the real sensitive strings that model contains (project name,
client, address, author, e-mail...), `[]` for a model with none. A task whose model has no canary file fails validation
(the script without `-Run`) before Revit starts. Never put a value that comes from your own machine in a canary file.

### Reports
Git ignores `evals/results/`; `-Label` copies the report, without transcript, to `evals/reports/`. The header of a report has the date,
commit, server version, AI model, AI client version, privacy level, level, passes, tool loading mode, MCP servers, Revit
version, the BIMproxy server version that measured, and the command line.

### Another MCP configuration (`-McpConfig`)
`.\scripts\eval.ps1 -Run -Task 20-count-doors -McpConfig C:\path\to\mcp.json`
- The file must be a JSON object with `mcpServers` and at least one server; each server name matches
  `^[A-Za-z0-9_-]+$`. A missing file, invalid JSON, no server or a bad name stops the script before Revit starts.
- The AI client gets that file with `--strict-mcp-config` and may use `mcp__<name>` for each server name, plus the tool
  search. Nothing else changes: same empty working folder, same `-ToolLoading`, same `-ClaudeModel`. Without `-McpConfig`
  the arguments are exactly what they were (the self-test compares them with a stored list).
- BIMproxy is the instrument: the model is opened, checked and scanned for leaks by BIMproxy whatever server the AI used,
  so the run needs the Debug add-in in Revit. The task fields `approve`, `expert` and `folders` configure BIMproxy only
  (the script prints a line when a selected task uses one).
- After each run the script stops the processes of every server whose `command` is the absolute path of an existing
  `.exe` and that started after the run began. Servers started by another command are left alone.
- The header says `MCP servers: <names> (custom configuration, SHA-256 <12 characters>)`: the content of the file is never
  copied into a report or onto the console. `-Label` is refused: `evals/reports` holds BIMproxy's numbers only, and the
  report of a custom run stays in `evals/results/<timestamp>/`.
- Checks judge results, never BIMproxy tool names: a question task compares the AI's answer (`answerNumber`) with a
  reference BIMproxy computes. Evaluations `122-script-module` and `123-task-report` check BIMproxy-only features.

## Task format (`tasks/*.json`)
- `id`, `model` (file in `tests/models`), `prompt`.
- `checks`: each check calls one BIMproxy tool on the model (`tool`, `arguments`) and measures either a number
  (`value`: JSON path such as `data.totalCount`) or a count of items (`items`: path to an array, with an optional
  `where` on a field: `equals`, `startsWith`, `notStartsWith`, `contains`).
- `expect`: `equals`, `min`, `max` on the value after the task, or `deltaEquals`, `deltaMin`, `deltaMax` against the value before.
- `runChecks` (optional): gates on the transcript of the run (evaluation `130-school-full`): `noInternalError` (no tool call answered `"code":"internal_error"`), `noConfirmationRequired` (none answered `confirmation_required`), `minVerifiedSteps` (at least n steps: a write call followed by a look at the result before the next write call: element geometry or bounding box, sketch, curtain grid, view capture or image, or a temporary `create_section`; names compare without `mcp__<server>__` and a leading `revit_`, so any server counts, but a code-execution call never does (it can write); `run_tool` and `run_write_tool` count as the tool they run, and the operations of `execute_batch` as separate calls). With `verifyParts` (the parts of the brief, each `{ name, writes: [{ tool (regex), match: [regex on the arguments] }] }`) a step is a part instead: it counts when a verification call comes after its last write, each verification call serving one part (the parts of a brief may be built in an interleaved order, and one look at several parts is fine as long as the run looks as many times as there are parts). A failure reads `run: ...` in "Failed checks".
- `maxNewIssues` (optional, integer): the task fails when the errors left in the model (`qa_check` summary, after minus before) exceed it.
- `expert` (optional): `{ "mode": "trust" }` (also `allowFilesAndNetwork`, `allowPrograms`, `dialogAnswers`). The runner sets the user's expert mode
  settings (ADR 0027) through the Debug dev method `bimproxy/dev/expertMode` for the task and puts the previous ones back afterwards. Only
  the tasks that need scripts (36) use it: expert mode is off in every other task.
- `folders` (optional): `[{ "alias": "exports", "write": true }]`. The runner creates a temporary folder for each alias, allows it
  through the Debug dev method `bimproxy/dev/files` for the task, restores the previous folders and deletes it afterwards.
- A folder may also list `copyModels`, `[{ "name": "<test model>.rvt", "as": "Maquette.rvt" }]`: the runner copies these test models
  into its temporary folder (linking tasks).
- `approve` (optional): `true` turns on approval in the BIMproxy window for writes and destructive changes during the
  task (headless Claude Code cancels MCP confirmation prompts) and the runner approves each card as the user would; the
  report counts them ("Approvals"). The user's setting is put back afterwards. Evaluation `54-large-s5-comment-empty-walls` (1,500 changes) uses it.
- `answerNumber` accepts digit groups written with a space, a no-break or thin space or a comma (`9 720`, `9,720`).
- A check with `dev` (`{ "method": "reports", "arguments": {...}, "value": "<JSON path>" }`) reads a number from a Debug dev method of the add-in (the reports left through `report_task`).
- A check with `files` (`{ "folder": alias, "filter": "*.pdf" }`) instead of `tool` counts the non-empty files of that folder.
- `answerNumber` instead of `expect`: the AI's final answer must contain the measured number.
- `answerNumber` or an `expect` value may come from the facts of a generated model instead of a tool:
  `"answerNumber": { "fact": "s1.doorsWithoutFireRatingInWallType" }`, `"expect": { "equals": "fact:s5.wallsWithEmptyComment" }`.
  Facts are read from `tests/models/<model>.facts.json`, written by the model's generator (a join, a comparison of two
  fields or a total that no single tool measures).

## Read chaining (ADR 0030): evaluations 50 to 56
The evaluations `50-large-*` to `56-large-*` run on `BIMproxy-Test-Large.rvt` (12 levels, 4,140 walls, 1,200 doors, 600 rooms,
432 plans; `tests/models/README.md`), generated by `.\scripts\models\generate-test-models.ps1 -Large`. They are the requests S1
to S7 of ADR 0030 (`docs/adr/0030-server-side-chaining.md`, Measurements): S1 to S5 need several reads (a join on ids, views against sheets, two
fields compared, totals, ids echoed into a write), S6 and S7 are controls where one tool already aggregates. The gate of
ADR 0030 compares their input tokens, output tokens, tool calls, turns and characters of tool results ("Tool result
chars", the intermediate data the AI read) before and after `read_chain`, with an equal or better success rate.

```powershell
.\scripts\eval.ps1 -Task 5?-large-*          # validation without AI: every check and fact on the untouched model
.\scripts\eval.ps1 -Run -Task 5?-large-*     # the measurement (7 evaluations, uses your Claude quota)
```

## School model (school extension tasks)
The tasks `110` to `119` and `130` run on `BIMproxy-Test-School.rvt` (and the `-Rotated` variant, turned by 17.3 degrees),
generated by `.\scripts\models\generate-school-model.ps1`: an existing wing with a free gable, the two straight walls of a low
wall, a toposolid sloping 4 %, and the `SC` types of the brief. The base model is the empty site; the expected numbers
(rotunda, low wall, slats, butterfly roof, slab and terrain volume, sub-regions) are in `BIMproxy-Test-School.facts.json`.
A task that starts from a prepared state uses a variant model, `BIMproxy-Test-School-<state>.rvt`, added by the change that brings the tool.

Evaluation `130-school-full` is the whole brief in one run, `approve` false, with `runChecks`. Gate of the school tasks (uses the maintainer's quota, only with the maintainer's go):

```powershell
.\scripts\eval.ps1 -Run -Level school -Passes 2 -TaskTimeoutSeconds 3600 -ClaudeModel claude-opus-5-5 -Label school
.\scripts\eval.ps1 -Task '130-*'    # validation without AI (needs Revit): every check fails on the untouched model, except the zero checks
```
