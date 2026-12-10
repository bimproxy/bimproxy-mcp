# BIMproxy evaluation 2026-12-08 20261208-114349

- Date: 2026-12-08
- Commit: c6808df
- Server version: 0.2.0-dev+c6808dfe905f5b5e8742dc6c64ce3f35c0a959fc
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 61-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p14-baseline-witness-61`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 61-plateau-m2-office | 1/1 | 20 | 21 | 9581 | 460422 | 4121 | 71186 | 46 | 0.56 | 0 | 0 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.56 USD, 460422 input tokens, 4121 output tokens, 20 tool calls, 71186 characters of tool results.
