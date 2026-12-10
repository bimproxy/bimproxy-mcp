# BIMproxy evaluation 2026-12-08 20261208-131117

- Date: 2026-12-08
- Commit: 1e1a0e1
- Server version: 0.2.0-dev+1e1a0e1ef0f4c5273d5187829e118510087b7f7d
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 61-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-witness-61`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 61-plateau-m2-office | 1/1 | 16 | 17 | 9267 | 338139 | 3249 | 45986 | 38 | 0.42 | 0 | 0 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.42 USD, 338139 input tokens, 3249 output tokens, 16 tool calls, 45986 characters of tool results.
