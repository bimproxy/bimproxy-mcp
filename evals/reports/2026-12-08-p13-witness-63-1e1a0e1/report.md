# BIMproxy evaluation 2026-12-08 20261208-131312

- Date: 2026-12-08
- Commit: 1e1a0e1
- Server version: 0.2.0-dev+1e1a0e1ef0f4c5273d5187829e118510087b7f7d
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 63-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p13-witness-63`

0 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 63-plateau-m4-floor | 0/1 | 7 | 8 | 9268 | 113706 | 2298 | 35563 | 27 | 0.28 | 0 | 0 | 0 | 0 | One floor more on level PM L3 (before 0, after 0); Exactly one floor on level PM L3 whose area is the exterior footprint minus the core (fact range) (before 0, after 0) |

Totals: 1 runs, 0 successes, cost 0.28 USD, 113706 input tokens, 2298 output tokens, 7 tool calls, 35563 characters of tool results.
