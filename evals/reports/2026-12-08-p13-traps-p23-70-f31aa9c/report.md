# BIMproxy evaluation 2026-12-08 20261208-181330

- Date: 2026-12-08
- Commit: f31aa9c
- Server version: 0.2.0-dev+f31aa9c8373ecbaef9620173d66d61a01e8d96a7
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 70-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-traps-p23-70`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 70-rotated-partition-on-grid | 2/2 | 12 (11-13) | 13 (12-14) | 9336 (9318-9353) | 220908 (184437-257378) | 2927 (2864-2989) | 32136 (31130-33141) | 35 (34-35) | 0.31 (0.29-0.32) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.61 USD, 441815 input tokens, 5853 output tokens, 24 tool calls, 64271 characters of tool results.
