# BIMproxy evaluation 2026-12-08 20261208-132721

- Date: 2026-12-08
- Commit: 8007d99
- Server version: 0.2.0-dev+8007d99a6b5280f3c853dba8dc27f015e0fbb94c
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 67-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p1-67`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 67-plateau-m8-trap-off-grid-core | 1/1 | 12 | 13 | 9248 | 249078 | 2493 | 36857 | 31 | 0.33 | 0 | 0 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.33 USD, 249078 input tokens, 2493 output tokens, 12 tool calls, 36857 characters of tool results.
