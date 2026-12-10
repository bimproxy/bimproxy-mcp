# BIMproxy evaluation 2026-12-08 20261208-133142

- Date: 2026-12-08
- Commit: 8007d99
- Server version: 0.2.0-dev+8007d99a6b5280f3c853dba8dc27f015e0fbb94c
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 73-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p1-73`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 73-rotated-missing-partitions | 1/1 | 13 | 14 | 9368 | 267874 | 3679 | 35877 | 42 | 0.37 | 0 | 0 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.37 USD, 267874 input tokens, 3679 output tokens, 13 tool calls, 35877 characters of tool results.
