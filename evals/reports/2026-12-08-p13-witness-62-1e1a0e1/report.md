# BIMproxy evaluation 2026-12-08 20261208-131217

- Date: 2026-12-08
- Commit: 1e1a0e1
- Server version: 0.2.0-dev+1e1a0e1ef0f4c5273d5187829e118510087b7f7d
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 62-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-witness-62`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 62-plateau-m3-columns | 1/1 | 12 | 13 | 9244 | 251395 | 2330 | 45662 | 32 | 0.38 | 0 | 1 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.38 USD, 251395 input tokens, 2330 output tokens, 12 tool calls, 45662 characters of tool results.
