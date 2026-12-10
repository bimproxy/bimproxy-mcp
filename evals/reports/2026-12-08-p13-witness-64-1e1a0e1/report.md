# BIMproxy evaluation 2026-12-08 20261208-131402

- Date: 2026-12-08
- Commit: 1e1a0e1
- Server version: 0.2.0-dev+1e1a0e1ef0f4c5273d5187829e118510087b7f7d
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 64-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-witness-64`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 64-plateau-m5-copy-layout | 1/1 | 13 | 14 | 9309 | 397823 | 5394 | 45939 | 60 | 0.48 | 0 | 0 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.48 USD, 397823 input tokens, 5394 output tokens, 13 tool calls, 45939 characters of tool results.
