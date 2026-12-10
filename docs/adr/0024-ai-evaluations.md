# ADR 0024: AI evaluations

Status: accepted.

## Context
The AI evaluations are 20 to 50 natural-language tasks with an automatic success check on a test model, run through a real
MCP client, measuring success rate, tool calls and tokens, comparable between versions. The first set has 20 tasks,
run with the Protected privacy level.

## Decision
- **Tasks**: `evals/tasks/<id>.json` with `prompt` (English, some French), `model` (test model file), optional
  `setup` (dev pipe actions on the fresh copy) and `check` (a list of assertions evaluated through the dev pipe after
  the run: element counts by category and level, parameter values, view or sheet existence, names matching a
  pattern, "model unchanged").
- **Runner**: `scripts/eval.ps1`, Windows only, needs Revit 2027. For each task: fresh copy of the model, Revit
  started by `start-revit.ps1`, the prompt sent to headless Claude Code (`claude -p --output-format stream-json`)
  with an MCP configuration that contains BIMproxy only and allows only BIMproxy tools, then the checks, then
  `stop-revit.ps1`. Uses the developer's Claude account; no API key in the repository, and BIMproxy itself still makes
  no network call.
- **Metrics** from the stream: success, number of tool calls, tool errors, input and output tokens, duration. Report
  `evals/reports/<date>-<version>.md` (committed) and JSON (ignored), with the difference to the previous report.
- **Cost control**: the runner takes `-Task` and `-Limit`; the full suite is run before each release and
  before a release, not on every commit, and not in CI.
- **Leak check**: every tool result in the stream is scanned for the canary values of the model; one leak fails the
  run whatever the task result.

## Rejected options
- Direct API calls with a key: needs a paid API key and a secret on the machine.
- A scripted fake AI: measures nothing about tool descriptions, which is the point.

## Amendment 2026-12-07: bench v2
- **New measures** in every run: input tokens of the first turn (`input + cache creation + cache read` of the first
  assistant event: the fixed cost of a turn); errors left in the model (`qa_check` summary before and after the AI,
  called by the script and not counted in tool calls, turns or tokens; optional task field `maxNewIssues`); and the leak
  scan promised above, now implemented: each model has `tests/models/<name>.canaries.json`, the tool results and the final
  answer are scanned ignoring case and accents, a hit fails the task (`leak: <index>`), and a task whose model has no
  canary file fails validation.
- **Three levels**: `-Level smoke` (the tasks of `evals/levels.json`, 1 pass), `gate` (needs `-Task`, 3 passes), `full`
  (every task, 3 passes); `-Passes` overrides. The script prints the number of runs before it starts the AI. With several
  passes the report gives successes `k/n` and mean (min-max).
- **Committed reports**: `-Label` also writes `evals/reports/<date>-<label>-<commit>/report.md` and `report.json` (no
  transcript; transcripts stay in the ignored `evals/results/`). The header records date, commit, server version, AI
  model, client version, privacy level, level, passes, tool loading mode and command line. This replaces the report path
  planned in the Decision above.
- **Tool loading mode**: `-ToolLoading deferred` (default, today's behaviour: `--tools ToolSearch`, definitions loaded on
  demand) or `eager` (`ENABLE_TOOL_SEARCH=false` in the client's environment, same `--tools ToolSearch`, so that the
  only difference is where the tool definitions are). Verified by measure on task `20-count-doors`: first-turn input
  9,232 tokens deferred, 21,942 eager (+12,710). Reports `evals/reports/2026-12-07-p01-deferred-*` and `-p01-eager-*`.
- `-SelfTest` checks the parser, the first-turn measure, the leak scan and the aggregation on `evals/fixtures` without
  Revit, server or AI.

## Amendment 2026-12-08: public bench
The bench can now be run by anyone and with any MCP client configuration (`-McpConfig`), its committed reports are
listed in `evals/reports/INDEX.md` (`-Index`), the report header names the servers, the Revit version and the BIMproxy
server that measured, and `docs/bench.md` publishes the numbers. The rules for comparing two reports and for claiming a
gain are in ADR 0035.
