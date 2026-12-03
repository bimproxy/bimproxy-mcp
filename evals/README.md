# AI evaluations

Tasks written in natural language (in French), each with checks that BIMproxy verifies
automatically on the model after the task. Each task runs on a fresh copy of its test model, through
headless Claude Code whose only tools are BIMproxy's, in the Protected privacy level.

## Run
- `.\scripts\eval.ps1`: validation without AI. Opens each test model once and measures every check on the untouched
  model. Nothing is sent to an AI.
- `.\scripts\eval.ps1 -Run -Task 01-*`: one task with Claude (uses your own Claude account and quota).
- `.\scripts\eval.ps1 -Run`: every task (one Revit restart per task plus the AI time; it uses your quota, so run it deliberately).
- Claude Code is found on the PATH, in the Claude desktop app's data folder, or through `BIMPROXY_CLAUDE_EXE`. The
  server is the deployed development server (`.\scripts\deploy.ps1`).

Results go to `evals/results/<timestamp>/` (not committed): `report.md` (success rate, tool calls, turns, input and
output tokens, duration per task, failed checks), `report.json`, and one transcript per task. Compare two reports to
compare two versions.

## Task format (`tasks/*.json`)
- `id`, `model` (file in `tests/models`), `prompt`.
- `checks`: each check calls one BIMproxy tool on the model (`tool`, `arguments`) and measures either a number
  (`value`: JSON path such as `data.totalCount`) or a count of items (`items`: path to an array, with an optional
  `where` on a field: `equals`, `startsWith`, `notStartsWith`, `contains`).
- `expect`: `equals`, `min`, `max` on the value after the task, or `deltaEquals`, `deltaMin` against the value before.
- `expert` (optional): `{ "mode": "trust" }` (also `allowFilesAndNetwork`, `allowPrograms`, `dialogAnswers`). The runner sets the user's expert mode
  settings (ADR 0027) through the Debug dev method `bimproxy/dev/expertMode` for the task and puts the previous ones back afterwards. Only
  the tasks that need scripts (36) use it: expert mode is off in every other task.
- `folders` (optional): `[{ "alias": "exports", "write": true }]`. The runner creates a temporary folder for each alias, allows it
  through the Debug dev method `bimproxy/dev/files` for the task, restores the previous folders and deletes it afterwards.
- A folder may also list `copyModels`, `[{ "name": "<test model>.rvt", "as": "Maquette.rvt" }]`: the runner copies these test models
  into its temporary folder (linking tasks).
- A check with `files` (`{ "folder": alias, "filter": "*.pdf" }`) instead of `tool` counts the non-empty files of that folder.
- `answerNumber` instead of `expect`: the AI's final answer must contain the measured number.
