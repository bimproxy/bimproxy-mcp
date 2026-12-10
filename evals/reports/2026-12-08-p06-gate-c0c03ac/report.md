# BIMproxy evaluation 2026-12-08 20261208-102121

- Date: 2026-12-08
- Commit: c0c03ac
- Server version: 0.2.0-dev+c0c03acc01911240dc9cb1e333bf7bd98bec2f08
- AI model: claude-opus-5-5
- AI client: 2.1.337 (Claude Code)
- Privacy level: Protected
- Level: none
- Passes: 3
- Tool loading: deferred
- Command: `.\scripts\eval.ps1 -Run -Task 54-large-s5-* -TaskTimeoutSeconds 1500 -ClaudeModel claude-opus-5-5 -Passes 3 -Label p06-gate`

3 / 3 runs passed.

| Task | Passed | Tool calls | Turns | First-turn input | Input tokens | Output tokens | Tool result chars | Seconds | Cost USD | New issues | Resolved issues | Leaks | Approvals | Failed checks |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 54-large-s5-comment-empty-walls | 3/3 | 11.3 (9-13) | 12.3 (10-14) | 9248 (9231-9256) | 120666 (97344-138307) | 3595 (2791-4180) | 9233 (6677-11462) | 50 (43-56) | 0.21 (0.19-0.24) | 0 | 0 | 0 | 1 |  |

Totals: 3 runs, 3 successes, cost 0.64 USD, 361998 input tokens, 10786 output tokens, 34 tool calls, 27699 characters of tool results.
