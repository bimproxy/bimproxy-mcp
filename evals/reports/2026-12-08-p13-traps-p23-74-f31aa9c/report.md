# BIMproxy evaluation 2026-12-08 20261208-182225

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 74-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-74`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 74-rotated-rooms | 2/2 | 17.5 (13-22) | 18.5 (14-23) | 9599 (9581-9616) | 418129 (350584-485674) | 5511 (4205-6817) | 50722 (44729-56715) | 58 (48-67) | 0.51 (0.44-0.59) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 1.03 USD, 836258 input tokens, 11022 output tokens, 35 tool calls, 101444 characters of tool results.
