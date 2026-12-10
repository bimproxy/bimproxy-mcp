# BIMproxy evaluation 2026-12-07 20261207-232414

- Date: 2026-12-07
- Commit: f7aa76f
- Server version: 0.2.0-dev+f7aa76fbeb59ca877716df1c62ed375eaf4dfece
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 1
- Tool loading: eager
- Command: `.\scripts\eval.ps1 -Run -Task 20-count-doors -ToolLoading eager -Label p01-eager`

1 / 1 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 20-count-doors | 1/1 | 1 | 2 | 21942 | 44889 | 67 | 1850 | 4 | 0.19 | 0 | 0 | 0 |  |

Totals: 1 runs, 1 successes, cost 0.19 USD, 44889 input tokens, 67 output tokens, 1 tool calls, 1850 characters of tool results.
