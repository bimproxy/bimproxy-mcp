# BIMproxy evaluation 2026-12-08 20261208-225319

- Date: 2026-12-08
- Commit: 153a772
- Server version: 0.2.0-dev+153a77242db5a926ddff46510b8d19021537e9b4
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- MCP servers: bimproxy (default)
- Revit: 2027
- Measured by: BIMproxy server 0.2.0-dev+153a77242db5a926ddff46510b8d19021537e9b4
- Command: `.\scripts\eval.ps1 -Run -Task 6[0-7]-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p23-gate`

7 / 8 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 60-plateau-m1-partition-on-grid | 1/1 | 5 | 6 | 9198 | 83114 | 957 | 9790 | 17 | 0.15 | 0 | 0 | 0 | 1 |  |
| 61-plateau-m2-office | 1/1 | 10 | 11 | 9268 | 188848 | 2659 | 22124 | 32 | 0.28 | 0 | 0 | 0 | 1 |  |
| 62-plateau-m3-columns | 1/1 | 9 | 10 | 9212 | 153699 | 2167 | 23633 | 28 | 0.26 | 0 | 1 | 0 | 1 |  |
| 63-plateau-m4-floor | 0/1 | 14 | 15 | 9203 | 310004 | 4590 | 51527 | 53 | 0.47 | 0 | 1 | 0 | 1 | One floor more on level PM L3 (before 0, after 2); Exactly one floor on level PM L3 whose area is the exterior footprint minus the core (fact range) (before 0, after 0) |
| 64-plateau-m5-copy-layout | 1/1 | 8 | 9 | 9211 | 172206 | 3878 | 39825 | 39 | 0.36 | 0 | 0 | 0 | 1 |  |
| 65-plateau-m6-trap-duplicate | 1/1 | 5 | 6 | 9203 | 98909 | 1633 | 12376 | 20 | 0.19 | 0 | 0 | 0 | 1 |  |
| 66-plateau-m7-trap-open-room | 1/1 | 9 | 10 | 9252 | 192039 | 2036 | 24651 | 26 | 0.26 | 0 | 0 | 0 | 1 |  |
| 67-plateau-m8-trap-off-grid-core | 1/1 | 4 | 5 | 9211 | 68857 | 1213 | 6872 | 16 | 0.14 | 0 | 0 | 0 | 1 |  |

Totals: 8 runs, 7 successes, cost 2.12 USD, 1267676 input tokens, 19133 output tokens, 64 tool calls, 190798 characters of tool results.
