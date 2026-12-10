# BIMproxy evaluation 2026-12-08 20261208-224520

- Date: 2026-12-08
- Commit: ad63823
- Server version: 0.2.0-dev+ad638237fe9415ac348ce2c6685a5c38cc91c3ba
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 2
- Tool loading: deferred
- MCP servers: bimproxy (default)
- Revit: 2027
- Measured by: BIMproxy server 0.2.0-dev+ad638237fe9415ac348ce2c6685a5c38cc91c3ba
- Command: `.\scripts\eval.ps1 -Run -Task 65-plateau-* -Passes 2 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p22-gate-65rerun`

2 / 2 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 65-plateau-m6-trap-duplicate | 2/2 | 9.5 (9-10) | 10.5 (10-11) | 9334 (9317-9350) | 168580 (140585-196574) | 2637 (2626-2647) | 16067 (15730-16404) | 29 (28-29) | 0.25 (0.22-0.27) | 0 | 0 | 0 | 1 |  |

Totals: 2 runs, 2 successes, cost 0.49 USD, 337159 input tokens, 5273 output tokens, 19 tool calls, 32134 characters of tool results.
