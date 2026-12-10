# BIMproxy evaluation 2026-12-08 20261208-181523

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 71-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-71`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 71-rotated-office | 2/2 | 15 (13-17) | 16 (14-18) | 9438 (9420-9455) | 369777 (300720-438833) | 4715 (4162-5267) | 46431 (41974-50888) | 51 (44-57) | 0.47 (0.42-0.51) | 0 | 1 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.93 USD, 739553 input tokens, 9429 output tokens, 30 tool calls, 92862 characters of tool results.
