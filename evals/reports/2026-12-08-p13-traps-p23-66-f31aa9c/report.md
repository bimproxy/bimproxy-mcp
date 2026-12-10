# BIMproxy evaluation 2026-12-08 20261208-180917

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 66-plateau-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-66`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 66-plateau-m7-trap-open-room | 2/2 | 12 (8-16) | 13 (9-17) | 9326 (9308-9343) | 288308 (173268-403348) | 2885 (2004-3765) | 37643 (37585-37700) | 35 (26-43) | 0.36 (0.31-0.40) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.72 USD, 576616 input tokens, 5769 output tokens, 24 tool calls, 75285 characters of tool results.
