# BIMproxy evaluation 2026-12-08 20261208-180716

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 65-plateau-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-65`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 65-plateau-m6-trap-duplicate | 2/2 | 15 | 16 | 9242 (9224-9259) | 324069 (293468-354670) | 2973 (2889-3057) | 41301 (36323-46279) | 34 (31-37) | 0.39 (0.36-0.41) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.77 USD, 648138 input tokens, 5946 output tokens, 30 tool calls, 82602 characters of tool results.
