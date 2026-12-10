# BIMproxy evaluation 2026-12-08 20261208-132905

- Date: 2026-12-08
- Commit: 8007d99
- Server version: 0.2.0-dev+8007d99a6b5280f3c853dba8dc27f015e0fbb94c
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 71-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p1-71`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 71-rotated-office | 1/1 | 15 | 16 | 9362 | 384935 | 4369 | 44848 | 51 | 0.45 | 0 | 1 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.45 USD, 384935 input tokens, 4369 output tokens, 15 tool calls, 44848 characters of tool results.
