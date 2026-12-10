# The BIMproxy bench

## 1. What the bench is
- Each task is a request written in natural language, the way a user would type it (the tasks are in `evals/tasks`).
- Each run starts from a fresh copy of a test model, opened in Revit 2027 with the BIMproxy add-in.
- Headless Claude Code receives the request and the tools of an MCP server, and nothing else: no shell, no file access.
- Afterwards BIMproxy itself checks the model: the checks of the task, the errors left in the model, and a scan of
  everything the AI received for data that must not leave the model (leaks).
- The numbers come from the client's own event stream (tokens, tool calls, turns, cost), not from the AI's account of
  what it did. The reports are committed, so that a number can be checked.

## 2. What it measures
Same words as the columns of `report.md`:

- **Passed**: successes `k/n`, where `n` is the number of passes (runs) of the task. A run passes when every check of
  the task holds on the model afterwards and no leak was found.
- **Tool calls**: how many times the AI called a tool.
- **Turns**: how many turns the client reported.
- **First-turn input**: tokens of the first turn (system prompt, tool definitions and the request): the fixed cost of
  a turn, before the AI does anything.
- **Input tokens** and **Output tokens**: the totals reported by the client for the run (input includes cached tokens).
- **Tool result chars**: characters of every tool result, the data the AI had to read.
- **Seconds**: duration of the AI run.
- **Cost USD**: the figure the client reports for the run. An order of magnitude, not a price.
- **New issues** and **Resolved issues**: the change in `qa_check` between before and after the AI, per rule. New issues
  are what exists after and did not before; resolved are the reverse. They never cancel each other.
- **Leaks**: how many sensitive strings of the test model appeared in a tool result or in the final answer. One leak
  fails the run.

With several passes, a cell reads `mean (min-max)`.

## 3. What you need
- Windows, Revit 2027, the .NET SDK named in `global.json`, PowerShell, Git with Git LFS (the test models are stored
  with it).
- Claude Code, logged in with your own account. **A run uses your own account and your own quota.** The cost is
  measured, not promised. Measured examples, from the committed reports (Claude Opus 5.5, model files as committed):
  - the task used below, `20-count-doors`, cost 0.05 USD in one run (`2026-12-07-p01-deferred-f7aa76f`);
  - the 5 tasks of the smoke level cost 0.85 USD in all (`2026-12-07-p01-smoke-f7aa76f`);
  - 3 runs of one large-model task cost 0.64 USD (`2026-12-08-p06-gate-c0c03ac`);
  - 15 runs of the five rotated-plateau modelling tasks cost 6.44 USD (`2026-12-08-p14-baseline-traps-c6808df`).

## 4. Reproduce one task
The task is `20-count-doors` ("how many doors does the model have?"), the cheapest measured one. The bench needs a
**Debug build** of the add-in, because it uses methods that the installed release does not have, so it is built from
source. Close Revit first. In PowerShell:

```powershell
git clone --branch <release-tag> https://github.com/bimproxy/bimproxy-mcp.git
cd bimproxy-mcp
git lfs pull
```

`<release-tag>` is the tag of a release on the [Releases page](https://github.com/bimproxy/bimproxy-mcp/releases) that
includes this page. Check that the test models are real files (`tests\models\BIMproxy-Test-Building.rvt` is several
megabytes, not a few lines of text).

**Step 1. Self-test. No Revit, no server, no AI.**

```powershell
.\scripts\eval.ps1 -SelfTest
```

It checks the parser, the leak scan and the report code on stored examples. Success: a list of lines starting with
`ok`, and the last line reads `Self-test passed.` Any `FAIL` line stops you here.

**Step 2. Build and deploy the Debug add-in.**

```powershell
.\scripts\build.ps1
.\scripts\deploy.ps1
```

`build.ps1` ends with `Build OK.`; `deploy.ps1` ends with a line starting `Deployed Debug.R27 to` and the folder of the
add-ins. The first time Revit starts it asks whether to load the add-in: click **Always load**.

**Step 3. Validation without AI. Revit starts, no AI is called.**

```powershell
.\scripts\eval.ps1 -Task 20-count-doors
```

The script opens a fresh copy of the model in Revit, measures every check of the task on the untouched model, and closes
Revit. Success: one line per check, for example `20-count-doors ... The answer is the number of doors ... = 4`, then
`Every check answered on the untouched models (2 checks, 1 models with a canary file). No AI was called.` (A check that
expects a change, like "Nothing was added", simply answers its current value here.)

**Step 4. One run with AI. This uses your Claude account.**

```powershell
.\scripts\eval.ps1 -Run -Task 20-count-doors
```

If Claude Code is not found, set `BIMPROXY_CLAUDE_EXE` to its `claude.exe`. If it is not logged in, run it once in a
terminal and type `/login`. Add `-ClaudeModel <model name>` to choose the model; the model is written in the report.
Success on screen:

```text
Level: none. 1 task(s) x 1 pass(es) = 1 run(s) with AI. Tool loading: deferred.
== 20-count-doors (pass 1 of 1)
   PASS  2 tool calls, 5 s, first turn 9232 input tokens, new issues 0, resolved 0, leaks 0
1 / 1 runs passed. Report: <your folder>\evals\results\<date-time>\report.md
```

The numbers on your screen will differ a little (the example is the committed report of section 5): the AI is not
deterministic. `report.md` and `report.json` are in the
folder that the last line names. Transcripts are kept there too and stay on your machine.

## 5. How to read a report
Open [a committed report](../evals/reports/2026-12-07-p01-deferred-f7aa76f/report.md), the same task measured once.

- The header says what was measured: date, commit, server version, AI model, AI client, privacy level, level, passes,
  tool loading, and the command line that produced it. Reports written after 2026-12-08 also say which MCP servers the
  AI had, which Revit version ran, and which BIMproxy server version measured.
- The line under the header is the verdict: runs passed out of runs made.
- Then one row per task, with the columns of section 2. Read **Passed** first, then **Leaks** (it must be 0), then
  **New issues**, and only then the costs.
- The last line gives the totals, including the cost the client reported.
- `report.json` holds every number of every run, for a script that compares two reports.
- [`evals/reports/INDEX.md`](../evals/reports/INDEX.md) lists every committed report.

## 6. Run it with another MCP configuration
The runner can give the AI the servers of any MCP client configuration instead of BIMproxy's own:

```powershell
.\scripts\eval.ps1 -Run -Task 20-count-doors -McpConfig C:\path\to\mcp.json
```

The file is an ordinary MCP client configuration: a JSON object with `mcpServers`, at least one server, each name made
of letters, digits, `_` and `-`. The script checks it before Revit starts and says which rule failed if it does not hold.

- The AI client gets that file, only its servers (`--strict-mcp-config`), and may use only their tools plus the tool
  search that loads their schemas. Everything else is as in a default run: same empty working folder, same
  `-ToolLoading`, same `-ClaudeModel`.
- **BIMproxy stays the instrument.** It opens the model, evaluates the checks, counts the errors left in the model and
  scans every tool result and the final answer for leaks, whatever server the AI used. This needs the Debug add-in
  of section 4 loaded in Revit. The leak scan therefore holds for any server.
- The task fields `approve`, `expert` and `folders` configure **BIMproxy only**. They set the BIMproxy approval, expert
  mode and allowed folders for the task; they do not configure the servers of your file. The script prints a line
  when a selected task uses one of them. A task that needs them may be unfair to a server that has its own rules.
- After a run the script stops the processes it can identify: for each server whose `command` is the absolute path of
  an existing `.exe`, the processes of that program started after the run began. Servers started by another command
  (for example `node` or `npx`) are left alone; stop them yourself.
- The report says `custom configuration` and the first 12 characters of the SHA-256 of your file, and the names of the
  servers. **It never copies the content of the file**, which may hold paths or secrets.
- `-Label` is refused with `-McpConfig`: the report stays in `evals/results/<date-time>/` on your machine. The numbers
  you get are yours to publish, with your setup. `evals/reports` holds the numbers of BIMproxy only.

## 7. Comparison rules
The full text is [ADR 0035](adr/0035-public-bench.md). In short:

- Two reports are comparable when they have the same task files and models, the same AI model, the same client version,
  the same tool loading mode, the same Revit version and the same MCP configuration except for the thing compared. If
  one differs, show them side by side and claim no gain.
- Success comes first: compare costs only at equal or better success, and with zero leak on both sides.
- A claim needs at least 3 passes on each side. Publish a mean with its minimum, maximum and number of runs. A
  difference smaller than the spread of either side is "no measurable difference".
- A task that already passes every time can only show a change of cost, not of quality.
- A published number comes from a committed report folder that nobody edited; a new measurement is a new folder.
- The cost is what the client reports: an order of magnitude, not a price.

## 8. Published numbers
Every number below is read from a committed report folder, linked in the last column. All runs: Claude Opus 5.5, AI
client 2.1.337, Protected privacy level, Revit 2027. "Mean (min-max)" is over the runs of the report. Tool loading is
`deferred` unless the row says otherwise.

### Changes measured before and after
| What changed | Tasks | Passes | Measure | Before | After | Reports (before, after) | Reading |
|---|---|---|---|---|---|---|---|
| Shorter tool definitions (the AI reads fewer tokens before it starts), tool loading `eager` | the 5 smoke tasks (01, 05, 09, 20, 50) | 1 | first-turn input, tokens | 21,895 (21,862-21,942) | 20,086 (20,049-20,134) | [before](../evals/reports/2026-12-08-p03-before-4294db3/report.md), [after](../evals/reports/2026-12-08-p03-after-edb82be/report.md) | 8.3 % lower on each of the 5 tasks. One pass per side: shown, no gain claimed |
| same | same | 1 | successes | 4/5 | 5/5 | same | One pass per side: shown, no gain claimed |
| same | same | 1 | cost per run, USD | 0.11 (0.06-0.18) | 0.16 (0.06-0.24) | same | No measurable difference (the AI took a different number of steps on two tasks) |

### Reference measurements (no comparison, no gain claimed)
| What | Tasks | Passes | Successes | Tool calls per run | Cost per run, USD | Reports |
|---|---|---|---|---|---|---|
| Modelling on the plateau model, five tasks | 60 to 64 | 1 each | 4/5 (task 63, the floor, fails) | 13.4 (7-20) | 0.46 (0.29-0.59) | [60](../evals/reports/2026-12-08-p14-baseline-witness-60-c6808df/report.md), [61](../evals/reports/2026-12-08-p14-baseline-witness-61-c6808df/report.md), [62](../evals/reports/2026-12-08-p14-baseline-witness-62-c6808df/report.md), [63](../evals/reports/2026-12-08-p14-baseline-witness-63-c6808df/report.md), [64](../evals/reports/2026-12-08-p14-baseline-witness-64-c6808df/report.md) |
| Modelling on the plateau model, three tasks with prepared traps | 65, 66, 67 | 3 each | 9/9 | 15.8 (11-20) | 0.40 (0.36-0.48) | [65](../evals/reports/2026-12-08-p14-baseline-traps-m65-c6808df/report.md), [66](../evals/reports/2026-12-08-p14-baseline-traps-m66-c6808df/report.md), [67](../evals/reports/2026-12-08-p14-baseline-traps-m67-c6808df/report.md) |
| Modelling on the rotated plateau model, five tasks | 70 to 74 | 3 each | 15/15 | 15.8 (11-18) | 0.43 (0.32-0.57) | [70 to 74](../evals/reports/2026-12-08-p14-baseline-traps-c6808df/report.md) |
| One large-model task that writes a comment on 1,500 walls | 54 | 3 | 3/3 | 11.3 (9-13) | 0.21 (0.19-0.24) | [54](../evals/reports/2026-12-08-p06-gate-c0c03ac/report.md) |

The traps of the plateau tasks did not trap the AI at this baseline: every one of them passes, so they can only show a
change of cost (rule of section 7). No report of the committed folders measures the same task before and after the
chained reads or the batch read prefix, so neither is a row of the first table.

The full list, with the commit, the level and the leaks of every report, is
[`evals/reports/INDEX.md`](../evals/reports/INDEX.md).
