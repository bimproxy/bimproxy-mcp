# BIMproxy evaluation 2026-12-08 20261208-223756

- Date: 2026-12-08
- Commit: ad63823
- Server version: 0.2.0-dev+ad638237fe9415ac348ce2c6685a5c38cc91c3ba
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: deferred
- MCP servers: bimproxy (default)
- Revit: 2027
- Measured by: BIMproxy server 0.2.0-dev+ad638237fe9415ac348ce2c6685a5c38cc91c3ba
- Command: `.\scripts\eval.ps1 -Run -Task 6[0-7]-plateau-* -Passes 1 -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Label p22-gate`

6 / 8 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 60-plateau-m1-partition-on-grid | 1/1 | 6 | 7 | 9306 | 95861 | 1169 | 11683 | 16 | 0.20 | 0 | 0 | 0 | 1 |  |
| 61-plateau-m2-office | 1/1 | 12 | 13 | 9382 | 196907 | 2966 | 39889 | 29 | 0.35 | 0 | 0 | 0 | 1 |  |
| 62-plateau-m3-columns | 1/1 | 12 | 13 | 9326 | 243671 | 2438 | 47647 | 30 | 0.39 | 0 | 1 | 0 | 1 |  |
| 63-plateau-m4-floor | 0/1 | 7 | 8 | 9317 | 110902 | 2109 | 32271 | 26 | 0.26 | 0 | 0 | 0 | 0 | One floor more on level PM L3 (before 0, after 0); Exactly one floor on level PM L3 whose area is the exterior footprint minus the core (fact range) (before 0, after 0) |
| 64-plateau-m5-copy-layout | 1/1 | 9 | 10 | 9325 | 226302 | 3684 | 60664 | 37 | 0.45 | 0 | 0 | 0 | 1 |  |
| 65-plateau-m6-trap-duplicate | 0/1 | 9 | 10 | 9317 | 149455 | 2585 | 17284 | 27 | 0.25 | 0 | 0 | 0 | 1 | The line of grid B holds exactly the expected number of partitions (a wall drawn over an existing one fails) (before 2, after 2); Two partitions of 6.0 m on the line (the missing segments, drawn per bay) (before 0, after 0) |
| 66-plateau-m7-trap-open-room | 1/1 | 13 | 14 | 9366 | 365687 | 3502 | 49913 | 39 | 0.45 | 0 | 0 | 0 | 1 |  |
| 67-plateau-m8-trap-off-grid-core | 1/1 | 12 | 13 | 9325 | 242084 | 2792 | 34612 | 31 | 0.32 | 0 | 0 | 0 | 1 |  |

Totals: 8 runs, 6 successes, cost 2.66 USD, 1630869 input tokens, 21245 output tokens, 80 tool calls, 293963 characters of tool results.
