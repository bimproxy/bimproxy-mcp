# ADR 0030: server-side chaining of reads

Status: accepted (2026-12-07), stage 1 gated by measurement (§Gate). Security-sensitive (a new egress path, ADR 0016).
No code yet. Study, assumptions and per-call numbers: the read-chaining study report (internal task notes).

## Context
Two published patterns let a model chain tool calls without reading every intermediate result: a "code mode" where the
MCP server exposes a search tool and an execute tool and the model writes a program that runs in a sandbox, and
"programmatic tool calling" where the client runs model-written code that calls the tools. Both attack two costs:
(1) tool descriptions fill the context, (2) every intermediate result goes through the model.

BIMproxy already answers (1): 26 core tools, the others behind `describe_capabilities`, `describe_tool`, `run_tool`
and `run_write_tool` (ADR 0022). For (2) it has `execute_batch` (ADR 0020): 1 to 100 **write** steps, `$<step>.<path>`
references resolved in Revit against the anonymized step results, one confirmation on the totals, one undo; read tools
are refused. `execute_csharp` (ADR 0027) does anything in one call but is off by default and is not a privacy boundary
(the script sees real data). The open question is (2) for **reads** on large models.

## Measurements (estimates from the documented response sizes, not runs)
Reference model: 12 levels, 4,000 walls, 1,200 doors, 600 rooms, 450 views. 800 bytes of envelope per response, pages
cut at 50,000 characters (`ResponseBudgetChars`), 1 token ≈ 3.5 bytes of JSON.

| # | Request | Today | One chained call | Gain |
|---|---|---|---|---|
| S1 | Doors without fire rating in walls of type X | 8 calls, 233 KB (66 k tokens); the AI intersects 400 host ids with 300 wall ids | 12 KB | 95 % |
| S2 | Views not on a sheet, grouped by level | 5 calls, 127 KB (36 k); join on view id | 18 KB (names) | 86 % |
| S3 | Rooms whose area differs from the programme area by more than 2 % | 6 calls, 275 KB (79 k); 600 comparisons by the AI | 4 KB | 98 % |
| S4 | Total wall length by type and level | 24 pages, 1.2 MB (337 k, over the context window); workaround: a temporary schedule, 4 calls, 2 writes, 44 KB | 13 KB, no write | 71 % (99 % vs. reading) |
| S5 | Comment on the 1,500 walls whose comment is empty | 4 calls, 147 KB in, **90 KB of ids written by the AI** (26 k output tokens) | 25 KB in, 0.4 KB out | 83 % in, 99 % out |
| S6 | Paint area per room at a level (control) | 3 calls, 25 KB: `compute_room_finishes` already aggregates | 23 KB | 9 % |
| S7 | Quick model audit (control) | 4 calls, 15 KB: `qa_check` summary, `model_statistics` | 14 KB | 10 % |

- The gain is concentrated on joins on ids (S1, S2), comparisons between two fields (S3), totals (S4) and ids echoed
  into a write (S5). Where a tool already aggregates (S6, S7), chaining only saves round trips.
- Chaining also removes what the AI does worst: intersecting hundreds of ids, comparing hundreds of numbers, copying
  1,500 ids into a write.
- On the evaluation models (a few dozen elements) every request stays under 10 KB: the gain needs real models, and the
  current AI evaluations cannot show it.

## Options
| | (a) Do nothing | (b) Declarative read chain, run by the server | (c) Sandboxed script against the tool API |
|---|---|---|---|
| Gain (S1 to S5) | none | 83 to 98 % (S5 needs stage 2) | same as (b); nothing in S1 to S7 needs more |
| Anonymization | unchanged | sees only rendered text; each output field keeps the class of its source field | sees only rendered text; built strings have no class: the whole result is one untrusted blob |
| Confirmation, dry run | unchanged | reads need none; stage 2 sends an ordinary `execute_batch` | one prompt per write in the middle of a run, no atomicity: writes refused |
| Revit thread, timeouts | unchanged | each step is a normal call; Revit free between steps; 10 min | same, plus loops: only caps bound the load |
| Engine, dependency | none | none (Core resolver extended) | Roslyn in the server (not a sandbox) or a script interpreter (new dependency) |
| Threat model | unchanged | bounded call amplification; new egress entry | new boundary: model-written code in the server process |
| Effort | 0 | about 3 work packages, then 1 for stage 2 | 4 to 6 work packages, a dependency decision, threat model rework |

## Decision (2026-12-07)
**Form (b), for every MCP client.** The contract changes below are authorized by this ADR (the rule that a contract changes only with an explicit authorization).

### Stage 1: `read_chain`
1. **Tool**: `read_chain`, risk read, read-only annotation, runs in the server, **in core** (27 tools): the gain comes
   from the AI using it without a discovery step; its description (about 0.9 k tokens per conversation) is accepted.
   Arguments: `steps` (1 to 10 `{tool, arguments}`, read tools only, core or optional; no view, write, script or meta
   tool), the `$<step>.<path>` references of `execute_batch` plus `[*]` (every item of an array; an `ids` argument is
   split to the tool's own maximum), and `return`: `where` (a field against a constant or another field, with an
   optional absolute or relative tolerance), `join` (on an id field of another step), `groupBy`, `count`, `sum`, `min`,
   `max`, `select`, `limit`. No string building, no loop, no function.
2. **Execution**: each step goes through `ToolCallBridge` exactly like a gateway call (ADR 0022): anti-loop, circuit
   breaker, bound cursors, page budget, the add-in's egress filter, journal and history under the inner tool name.
   The server follows `nextCursor` itself and sends a progress notification after each inner call. Caps are fixed
   constants of `BimproxyLimits` (not user settings, not enterprise policy in v1): 10 steps, 100 inner calls, 20,000
   items per step, `LongCallTimeout`. Inner calls count one by one in the circuit breaker. Every inner response must
   carry the `modelVersion` of the first one; otherwise the chain fails with the new error `model_changed_during_chain`
   (a result that mixes two model states is wrong: the AI runs the chain again).
3. **Anonymization by construction**: the server never sees a real value (ADR 0016 §1), so the chain filters, joins and
   counts what the AI would have read. No new data class: a derived-result entry of `EgressFilter` gives each output
   field the class of the input field it is copied from (and its `untrustedFields` path, from the inner tool's
   `ModelFields`); computed numbers are Technical. Joins and groups use ids; at Strict a comparison on a FreeText field
   is refused (masks of equal length compare equal). Aliases passed to later steps are restored by the add-in as today.
4. **`describe_tool` returns the output schema** of a tool, on demand only, so the AI writes valid paths.
5. **Journal**: no new IPC method, no protocol version change. Each inner call carries an optional `chainId` and step
   index and is journaled as today. The server writes the chain definition (steps and `return`, never results) into the
   journal entry of the first inner call. The final result is not journaled: it is derived from journaled reads.

### Amendment (2026-12-07): inner calls and the circuit breaker
Amends decision 2, "Inner calls count one by one in the circuit breaker". At the gate on the large model (gate
report of 2026-12-07, internal `read-chain-gate-report.md`), input tokens dropped by 48.7 % and success was
13/15 against 15/15; both failures were S1 refused with `circuit_open`, because the inner calls of one chain filled the
per-minute window (120 calls) meant for separate AI calls. Decision: a `read_chain` call counts once in the circuit
breaker, like any other call (rate, identical calls, consecutive failures under the name `read_chain`). Its inner calls
are refused while the circuit is open but are not counted, neither in the rate, nor as identical calls, nor as failures.
The chain stays bounded by its own fixed caps of `BimproxyLimits` (10 steps, 100 inner calls, 20,000 items per step,
`LongCallTimeout`), and a loop of chains still trips the breaker like a loop of any other call. Everything else in
decision 2 is unchanged. The gate verdict is not rerun; S1 and S5 are checked again after this change (same report,
section "Breaker fix, 2026-12-07").

### Gate
Measurement comes first. The first step (a generated large test model and evaluation tasks S1 to S5) is merged before any
`read_chain` code. Stage 1 is kept only if input tokens drop by at least half with an equal or better success rate.

#### Gate outcome and maintainer decision (2026-12-07)
The gate was **not met** as written: input tokens on S1 to S5 dropped by 48.7 % (50 % required) and success was
13/15 against 15/15. Both failures were `circuit_open` on S1, caused by decision 2 counting inner calls, which the
amendment above corrects; after it, S1 passed 3/3. The maintainer keeps stage 1 for 0.3 on these grounds, recorded
here so the gate is overridden openly and not silently:

- stage 1 is judged on the bulk reads it was built for, S1 to S4: input tokens −70.5 % (gate report), and the one
  reliability defect found is fixed and checked;
- S5 (+52 %) is a read-then-write task that stage 1 cannot serve; it is judged on stage 2, with its own gate;
- S3 shows no gain and S6/S7 are controls: the tool description keeps steering the AI to aggregating tools there.

Every later gate stays binding as written. Overriding one again requires the same written record.

### Stage 2 (decided only after stage 1 is measured and kept)
`execute_batch` takes an optional read prefix and `forEach` over its results. The server resolves them, then sends an
ordinary batch to Revit with the `modelVersion` of the first read: thresholds, elicitation, plan fingerprint (a
confirmed replay whose plan grew asks again), dry run, idempotency and the single undo are unchanged because Revit sees
a normal batch.

### Amendment (2026-12-08): stage 2, the read prefix of `execute_batch`
Stage 2 is built and judged on its own gate (S5). Contract changes authorized by this amendment: `read` on the request,
`forEach` on an operation, `read: {rows, innerCalls}` on the result, the error `chain_no_rows`.

- **Read prefix.** `read` holds `steps` (1 to 10, same type and rules as `read_chain`) and an optional `return` (same
  grammar). It runs in the server with the machinery of stage 1, reused as it is: step validation, references between
  read steps, page following, `ids` splitting, merge, the caps (`MaxChainSteps`, `MaxChainInnerCalls`,
  `MaxChainItemsPerStep`, `LongCallTimeout`), the check that every inner response has the model version and privacy level
  of the first one, progress after each inner call, and the journal (inner calls under their own tool name, chain id = the
  `execute_batch` call id, the `read` object as definition on the first inner call). The rows never reach the AI: the result
  only carries the two numbers. In `tools/list`, `read` is an object described in one line ("as in read_chain"): the full
  nested schema did not fit the size budget; the server parses it and refuses unknown members.
- **Two forms, and no other.** An array builder `{"forEach": "<$read array>", "item": <template>}` where an argument
  expects an array (no request of the catalog has an argument object made only of these two members; a test checks it),
  and `"forEach"` on an operation, which repeats it once per row. In a template or a repeated operation, a whole string
  `$item` or `$item.<path>` becomes the row or a value of it, keeping its JSON type. References to the read use the
  prefix `$read` (`$read.<n>.<path>`, `$read.return[.<path>]`, with `[*]`), which cannot be confused with `$<step>`, a
  reference to an earlier operation resolved in Revit as before. No nesting: one row variable per operation. `$item`
  outside a `forEach` and any of these forms in a batch without `read` are refused (`invalid_arguments`, naming the
  operation).
- **Splitting and limits.** An array built from rows longer than the `maxItems` of its argument (from the tool's input
  schema, never a hand-written table) splits the operation into consecutive operations, in row order
  (`set_parameters.changes` declares its 500 bound for this). After expansion the batch holds 1 to 100 operations, else
  `limit_exceeded` with the numbers of rows and operations. `$<step>` references written by the AI are renumbered; one
  that targets a split or repeated operation is refused. A `forEach` over zero rows refuses the whole batch with
  `chain_no_rows`, naming the read step: the filter may be wrong, and an error says more than a silent success.
- **Nothing sensitive is rebuilt, nothing damaged is written** (decision 3). Copied values are aliases or technical
  values, restored by the add-in as for any batch. A copied string that holds a mask, or ends with the truncation marker,
  is refused before anything reaches Revit. Every other copied string is escaped for the add-in, which reads
  `$<n>.<path>` in every string of a batch: a value read from the model never acts as a reference (T2).
- **The write pipeline is unchanged.** Revit receives an ordinary batch with the model version of the first read (a
  different `modelVersion` given by the AI is refused with `stale_model_version` before writing; a model change between
  the read and the write is refused by the add-in's own check). The read and the expansion run inside the idempotency
  coordinator: the derived key comes from the arguments as the AI sent them, so a retry replays the stored result without
  reading again. A confirmation replayed by the server (elicitation, approval in Revit) replays the expanded batch and does
  not read again; when the AI calls again with `confirm: true`, the read runs again and the plan fingerprint decides. One
  `execute_batch` call counts once in the circuit breaker; its inner reads take the path of `read_chain` (refused while
  the circuit is open, not counted). Dry run, thresholds and the single undo are those of any batch.
- **Result size.** With 1,500 changes the add-in lists every modified element (batch and steps) and 200 value changes:
  about 235,000 characters on the fake host, over the 100,000-character cap, which answers "applied, but too large"
  (`limit_exceeded`). A count instead of a full list belongs to a later change on the write result.
- **Gate.** S5 on the large model, three runs, kept only with 3/3 successes and mean output tokens at most 6,900 (baseline
  69,225 divided by 10). **Met on 2026-12-08** (commit `c0c03ac`): 3/3, mean output tokens 3,595 (−94.8 %), input
  120,666 (−75.7 %), 50 s instead of 454 s, 0.21 USD instead of 2.41; the AI used the read prefix by itself in every run.
  Every write answered "applied, but too large" (above), dry runs included, which costs the AI a few checking reads.

### Order of work
1. Step A: a large test model in `scripts/models/generate-test-models.ps1`, evaluation tasks S1 to S5, a baseline run.
2. Step B: Core resolver (`[*]`, `return` operators, class propagation), unit tests.
3. Step C: server orchestration, the derived-result egress entry, `chainId` in the journal, the canary leak test on the
   new entry, the threat model update (D3/D4, query oracle, T2); core budget test raised to 27 tools.
4. Gate: the evaluations of step A run again; stage 1 is kept or removed.
5. Stage 2 decision.

## Consequences
- No new dependency. Core: `[*]`, operators, class propagation. Server: orchestration and a derived-result entry in
  `EgressFilter` (the server's own filter is Strict with an empty table and would mask everything). Contracts:
  `read_chain` in core (the core budget test goes from 26 to 27 when the code lands), the output schema in
  `describe_tool`, the error `model_changed_during_chain`, an optional `chainId` and step index on inner calls.
- Threat model: D3/D4, one AI call causes up to 100 Revit calls (capped by the chain's own limits; the chain counts once in the breaker, amendment of 2026-12-07); I2/I4, unchanged
  by construction, but the new egress entry joins the canary leak test; query oracle (ADR 0016), a chain runs many `eq`
  probes in one turn (capped, each journaled); T2, operators never take a tool, field or operator name from model text.

## Rejected options
- **(c) for now.** Roslyn is already in the server, but model-written code there is not a sandbox: the process holds
  the pipe token, which is also the seal key of expert scripts (ADR 0027 §2), so an escape gives code execution as the
  user. It would sit behind the expert switch, where `execute_csharp` in read mode already answers in one call. A real
  interpreter with statement, memory and time caps is a new dependency plus a typed API for about 90 read tools.
- **Waiting for client-side programmatic tool calling**: it is not under BIMproxy's control nor available in every MCP
  client, and (b) gives one audit unit and BIMproxy's own anonymization guarantees in every client.
- **Read steps inside `execute_batch`, in Revit**: holds the main thread for the whole chain, reads need no transaction,
  and a read-only request would carry the destructive annotation of `execute_batch`.
- **Only targeted tool features** (host of a door, field-to-field filter, totals in `query_elements`): cheaper one by one,
  but each join is a separate change. They stay complements where one feature serves many requests.
