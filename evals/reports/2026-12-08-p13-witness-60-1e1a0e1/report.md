# BIMproxy evaluation 2026-12-08 20261208-131020

- Date: 2026-12-08
- Commit: 1e1a0e1
- Server version: 0.2.0-dev+1e1a0e1ef0f4c5273d5187829e118510087b7f7d
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 60-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-witness-60`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 60-plateau-m1-partition-on-grid | 1/1 | 13 | 14 | 9191 | 246895 | 1777 | 32250 | 29 | 0.31 | 0 | 0 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.31 USD, 246895 input tokens, 1777 output tokens, 13 tool calls, 32250 characters of tool results.
