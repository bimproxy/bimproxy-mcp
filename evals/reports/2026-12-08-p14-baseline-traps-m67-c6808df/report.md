# BIMproxy evaluation 2026-12-08 20261208-113959

- Date: 2026-12-08
- Commit: c6808df
- Server version: 0.2.0-dev+c6808dfe905f5b5e8742dc6c64ce3f35c0a959fc
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 3
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 67-plateau-* -Passes 3 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p14-baseline-traps-m67`

3 / 3 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 67-plateau-m8-trap-off-grid-core | 3/3 | 14 (11-18) | 15 (12-19) | 9478 (9455-9490) | 310337 (245011-417878) | 3211 (2539-4044) | 45728 (44478-46526) | 38 (31-50) | 0.39 (0.36-0.45) | 0 | 0 | 0 | 1 |  |

Totals: 3 runs, 3 successes, cost 1.17 USD, 931011 input tokens, 9634 output tokens, 42 tool calls, 137185 characters of tool results.
