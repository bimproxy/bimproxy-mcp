# BIMproxy evaluation 2026-12-08 20261208-113316

- Date: 2026-12-08
- Commit: c6808df
- Server version: 0.2.0-dev+c6808dfe905f5b5e8742dc6c64ce3f35c0a959fc
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 3
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 65-plateau-* -Passes 3 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p14-baseline-traps-m65`

3 / 3 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 65-plateau-m6-trap-duplicate | 3/3 | 16 (13-18) | 17 (14-19) | 9400 (9377-9412) | 344793 (291802-383707) | 3740 (2587-4319) | 36417 (33108-40169) | 44 (33-50) | 0.39 (0.36-0.41) | 0 | 0 | 0 | 1 |  |

Totals: 3 runs, 3 successes, cost 1.16 USD, 1034380 input tokens, 11220 output tokens, 48 tool calls, 109251 characters of tool results.
