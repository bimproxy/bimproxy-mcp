# BIMproxy evaluation 2026-12-08 20261208-180555

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 74-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p1-74`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 74-rotated-rooms | 1/1 | 13 | 14 | 9306 | 394563 | 5080 | 68597 | 53 | 0.58 | 0 | 0 | 0 | 1 |  |

Totals: 1 runs, 1 successes, cost 0.58 USD, 394563 input tokens, 5080 output tokens, 13 tool calls, 68597 characters of tool results.
