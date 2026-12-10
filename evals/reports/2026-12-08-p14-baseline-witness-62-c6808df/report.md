# BIMproxy evaluation 2026-12-08 20261208-112934

- Date: 2026-12-08
- Commit: c6808df
- Server version: 0.2.0-dev+c6808dfe905f5b5e8742dc6c64ce3f35c0a959fc
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 62-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p14-baseline-witness-62`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 62-plateau-m3-columns | 1/1 | 14 | 15 | 9284 | 256459 | 2844 | 74399 | 36 | 0.50 | 0 | 1 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.50 USD, 256459 input tokens, 2844 output tokens, 14 tool calls, 74399 characters of tool results.
