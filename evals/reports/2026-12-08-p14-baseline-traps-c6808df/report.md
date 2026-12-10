# BIMproxy evaluation 2026-12-08 20261208-111041

- Date: 2026-12-08
- Commit: c6808df
- Server version: 0.2.0-dev+c6808dfe905f5b5e8742dc6c64ce3f35c0a959fc
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 3
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 7?-rotated-* -Passes 3 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p14-baseline-traps`

15 / 15 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 70-rotated-partition-on-grid | 3/3 | 14.7 (11-18) | 15.7 (12-19) | 9255 (9237-9264) | 293481 (231121-379028) | 3312 (3035-3606) | 38353 (35138-41909) | 38 (35-43) | 0.35 (0.32-0.40) | 0 | 0 | 0 | 1 |  |
| 71-rotated-office | 3/3 | 16.7 (15-18) | 17.7 (16-19) | 9331 | 345741 (299011-381722) | 4438 (4256-4535) | 53225 (47782-56137) | 47 (45-48) | 0.46 (0.45-0.47) | 0 | 1 | 0 | 1 |  |
| 72-rotated-close-bay | 3/3 | 15.7 (15-16) | 16.7 (16-17) | 9329 | 353637 (310261-401803) | 3848 (3537-4105) | 45662 (43141-48711) | 46 (43-50) | 0.41 (0.40-0.42) | 0 | 0 | 0 | 1 |  |
| 73-rotated-missing-partitions | 3/3 | 16.3 (15-18) | 17.3 (16-19) | 9271 | 337260 (328994-343431) | 4955 (4594-5168) | 46701 (45792-47469) | 53 (49-55) | 0.45 (0.44-0.45) | 0 | 0 | 0 | 1 |  |
| 74-rotated-rooms | 3/3 | 15.7 (15-16) | 16.7 (16-17) | 9387 | 413135 (363030-470062) | 4622 (4305-5105) | 57334 (48193-73112) | 54 (52-57) | 0.49 (0.42-0.57) | 0 | 0 | 0 | 1 |  |

Totals: 15 runs, 15 successes, cost 6.44 USD, 5229760 input tokens, 63526 output tokens, 237 tool calls, 723827 characters of tool results.
