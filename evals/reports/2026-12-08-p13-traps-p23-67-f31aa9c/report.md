# BIMproxy evaluation 2026-12-08 20261208-181128

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 67-plateau-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-67`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 67-plateau-m8-trap-off-grid-core | 2/2 | 12.5 (12-13) | 13.5 (13-14) | 9320 (9302-9337) | 252470 (232562-272377) | 2844 (2750-2937) | 33478 (33188-33768) | 36 (35-37) | 0.33 (0.32-0.34) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.66 USD, 504939 input tokens, 5687 output tokens, 25 tool calls, 66956 characters of tool results.
