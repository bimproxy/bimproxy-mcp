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
