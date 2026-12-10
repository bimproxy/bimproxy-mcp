# BIMproxy evaluation 2026-12-08 20261208-182009

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 73-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-73`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 73-rotated-missing-partitions | 2/2 | 13 (12-14) | 14 (13-15) | 9448 (9430-9465) | 303423 (277042-329803) | 4110 (3912-4307) | 33920 (32855-34984) | 45 (41-48) | 0.39 (0.38-0.39) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.77 USD, 606845 input tokens, 8219 output tokens, 26 tool calls, 67839 characters of tool results.
