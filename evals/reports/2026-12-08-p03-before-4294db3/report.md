# BIMproxy evaluation 2026-12-08 20261208-000410

- Date: 2026-12-08
- Commit: 4294db3
- Server version: 0.2.0-dev+4294db3fd5a82cf49cd30ae95bdb4904bc2d4b92
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: smoke
- Passes: 1
- Tool loading: eager
- Command: `.\scripts\eval.ps1 -Run -Level smoke -Passes 1 -ToolLoading eager -ClaudeModel claude-opus-5-5 -Label p03-before`

4 / 5 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 01-create-level | 0/1 | 2 | 3 | 21862 | 45354 | 695 | 3587 | 10 | 0.08 | 0 | 0 | 0 | 0 | A level named B L02 exists (before 0, after 0); Exactly one level was added (before 3, after 3) |
| 05-wall-comments | 1/1 | 3 | 4 | 21884 | 93081 | 1189 | 4485 | 15 | 0.11 | 0 | 0 | 0 | 0 |  |
| 09-wall-rectangle | 1/1 | 5 | 6 | 21906 | 126860 | 1321 | 9853 | 17 | 0.14 | 0 | 1 | 0 | 0 |  |
| 20-count-doors | 1/1 | 1 | 2 | 21880 | 44065 | 160 | 331 | 5 | 0.06 | 0 | 0 | 0 | 0 |  |
| 50-large-s1-doors-fire-walls | 1/1 | 7 | 8 | 21942 | 139371 | 1819 | 15517 | 20 | 0.18 | 0 | 0 | 0 | 0 |  |

Totals: 5 runs, 4 successes, cost 0.56 USD, 448731 input tokens, 5184 output tokens, 18 tool calls, 33773 characters of tool results.
