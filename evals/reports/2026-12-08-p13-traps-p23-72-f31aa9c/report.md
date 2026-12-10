# BIMproxy evaluation 2026-12-08 20261208-181756

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 72-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-72`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 72-rotated-close-bay | 2/2 | 14 (13-15) | 15 (14-16) | 9471 (9453-9488) | 352138 (310452-393824) | 3942 (3853-4030) | 37616 (37036-38196) | 44 (41-46) | 0.40 (0.40-0.41) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.81 USD, 704276 input tokens, 7883 output tokens, 28 tool calls, 75232 characters of tool results.
