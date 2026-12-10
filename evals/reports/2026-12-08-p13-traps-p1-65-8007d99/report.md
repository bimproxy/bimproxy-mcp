# BIMproxy evaluation 2026-12-08 20261208-132513

- Date: 2026-12-08
- Commit: 8007d99
- Server version: 0.2.0-dev+8007d99a6b5280f3c853dba8dc27f015e0fbb94c
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 65-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p1-65`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 65-plateau-m6-trap-duplicate | 1/1 | 16 | 17 | 9179 | 349303 | 3004 | 38700 | 38 | 0.37 | 0 | 0 | 0 | 2 |  |

Totals: 1 runs, 1 successes, cost 0.37 USD, 349303 input tokens, 3004 output tokens, 16 tool calls, 38700 characters of tool results.
