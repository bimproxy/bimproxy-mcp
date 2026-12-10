# BIMproxy evaluation 2026-12-08 20261208-095003

- Date: 2026-12-08
- Commit: 9f0e8d6
- Server version: 0.2.0-dev+9f0e8d65e2bbbf5c5fb8976b8a39b33686e3b530
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 6?-plateau-* -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p02-baseline`

7 / 8 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 60-plateau-m1-partition-on-grid | 1/1 | 15 | 16 | 9583 | 284345 | 2121 | 37813 | 30 | 0.35 | 0 | 0 | 0 | 1 |  |
| 61-plateau-m2-office | 1/1 | 18 | 19 | 9663 | 387329 | 3355 | 52539 | 42 | 0.47 | 0 | 0 | 0 | 1 |  |
| 62-plateau-m3-columns | 1/1 | 16 | 17 | 9607 | 258875 | 2750 | 56904 | 35 | 0.43 | 0 | 1 | 0 | 1 |  |
| 63-plateau-m4-floor | 0/1 | 9 | 10 | 9598 | 168652 | 3350 | 44238 | 40 | 0.37 | 0 | 0 | 0 | 0 | One floor more on level PM L3 (before 0, after 0); Exactly one floor on level PM L3 whose area is the exterior footprint minus the core (fact range) (before 0, after 0) |
| 64-plateau-m5-copy-layout | 1/1 | 9 | 10 | 9606 | 251777 | 2983 | 72619 | 36 | 0.48 | 0 | 0 | 0 | 1 |  |
| 65-plateau-m6-trap-duplicate | 1/1 | 17 | 18 | 9598 | 341116 | 3175 | 42335 | 38 | 0.39 | 0 | 0 | 0 | 1 |  |
| 66-plateau-m7-trap-open-room | 1/1 | 17 | 18 | 9647 | 453886 | 3561 | 54532 | 43 | 0.48 | 0 | 0 | 0 | 1 |  |
| 67-plateau-m8-trap-off-grid-core | 1/1 | 17 | 18 | 9606 | 326091 | 3187 | 36584 | 41 | 0.37 | 0 | 0 | 0 | 1 |  |

Totals: 8 runs, 7 successes, cost 3.35 USD, 2472071 input tokens, 24482 output tokens, 118 tool calls, 397564 characters of tool results.
