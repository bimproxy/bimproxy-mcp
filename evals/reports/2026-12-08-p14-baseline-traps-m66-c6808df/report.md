# BIMproxy evaluation 2026-12-08 20261208-113646

- Date: 2026-12-08
- Commit: c6808df
- Server version: 0.2.0-dev+c6808dfe905f5b5e8742dc6c64ce3f35c0a959fc
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 3
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 66-plateau-* -Passes 3 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p14-baseline-traps-m66`

3 / 3 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 66-plateau-m7-trap-open-room | 3/3 | 17.3 (14-20) | 18.3 (15-21) | 9484 (9461-9496) | 430101 (340833-534163) | 3427 (2737-3965) | 48206 (43121-54577) | 42 (35-51) | 0.43 (0.38-0.48) | 0 | 0 | 0 | 1 |  |

Totals: 3 runs, 3 successes, cost 1.30 USD, 1290302 input tokens, 10280 output tokens, 52 tool calls, 144617 characters of tool results.
