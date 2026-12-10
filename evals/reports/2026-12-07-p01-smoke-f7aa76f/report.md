# BIMproxy evaluation 2026-12-07 20261207-231920

- Date: 2026-12-07
- Commit: f7aa76f
- Server version: 0.2.0-dev+f7aa76fbeb59ca877716df1c62ed375eaf4dfece
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: smoke
- Passes: 1
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Level smoke -Label p01-smoke`

5 / 5 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 01-create-level | 1/1 | 6 | 7 | 9210 | 69375 | 1180 | 11105 | 14 | 0.15 | 1 | 0 | 0 |  |
| 05-wall-comments | 1/1 | 5 | 6 | 9236 | 81138 | 1602 | 6540 | 17 | 0.15 | 0 | 0 | 0 |  |
| 09-wall-rectangle | 1/1 | 6 | 7 | 9258 | 98544 | 1605 | 12988 | 16 | 0.19 | -1 | 0 | 0 |  |
| 20-count-doors | 1/1 | 2 | 3 | 9232 | 30866 | 197 | 645 | 5 | 0.07 | 0 | 0 | 0 |  |
| 50-large-s1-doors-fire-walls | 1/1 | 11 | 12 | 9294 | 168889 | 2688 | 32331 | 27 | 0.30 | 0 | 0 | 0 |  |

Totals: 5 runs, 5 successes, cost 0.85 USD, 448812 input tokens, 7272 output tokens, 30 tool calls, 63609 characters of tool results.
