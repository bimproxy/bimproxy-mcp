# BIMproxy evaluation 2026-12-08 20261208-000723

- Date: 2026-12-08
- Commit: edb82be
- Server version: 0.2.0-dev+edb82be6c0210baaa4fa209a137c729d0a583864
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: smoke
- Passes: 1
- Tool loading: eager
- Command: `.\scripts\eval.ps1 -Run -Level smoke -Passes 1 -ToolLoading eager -ClaudeModel claude-opus-5-5 -Label p03-after`

5 / 5 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 01-create-level | 1/1 | 5 | 6 | 20049 | 109428 | 912 | 6687 | 14 | 0.23 | 1 | 0 | 0 | 0 |  |
| 05-wall-comments | 1/1 | 3 | 4 | 20076 | 85934 | 1227 | 4485 | 16 | 0.11 | 0 | 0 | 0 | 0 |  |
| 09-wall-rectangle | 1/1 | 5 | 6 | 20098 | 122798 | 1425 | 13136 | 18 | 0.15 | 0 | 1 | 0 | 0 |  |
| 20-count-doors | 1/1 | 1 | 2 | 20072 | 41191 | 42 | 2007 | 4 | 0.06 | 0 | 0 | 0 | 0 |  |
| 50-large-s1-doors-fire-walls | 1/1 | 14 | 15 | 20134 | 267105 | 3211 | 16912 | 33 | 0.24 | 0 | 0 | 0 | 0 |  |

Totals: 5 runs, 5 successes, cost 0.79 USD, 626456 input tokens, 6817 output tokens, 28 tool calls, 43227 characters of tool results.
