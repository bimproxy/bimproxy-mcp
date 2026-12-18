# ADR 0029: update notice, off unless the user turns it on

Status: accepted (2026-12-04). Security-sensitive. Updates `docs/security/threat-model.md` (I1, I5) and makes the one exception
to principle 3 of the specification ("zero outbound network"), decided by the product owner on 2026-12-04.

## Context
BIMproxy has no network at run time. A user therefore never learns that a new version exists, including a version
that fixes a security problem. The product owner wants the user to be told, **only if the user chooses it**.

## Decision

### 1. The user's choice, nowhere else
- Setup welcome screen: the box "Tell me when a new version is out", **unchecked** unless the previous install had it
  on. Silent install: `/UPDATENOTICE=on` or `off`; without it the previous choice is kept. `install.ps1 -UpdateNotice on|off`.
- Revit, BIMproxy settings, section "Updates": the same switch, the status ("Up to date · checked on ...", "Version X
  is available") and "Check now" / "See what's new".
- Never chosen means off. Turned off means no request at all, and nothing shown, even a version found earlier.
- An administrator turns it off for a computer or a user with the policy value
  `HKLM` or `HKCU\SOFTWARE\Policies\BIMproxy`, `UpdateNotice` (DWORD) = `0`. The setup box and the switch are then
  greyed out and nothing is ever requested.
- The state lives in `%LOCALAPPDATA%\BIMproxy\updates.json` (`notify`, `lastCheckUtc`, `latestVersion`,
  `dismissedVersion`, `etag`), separate from `settings.json`, so that the setup can write the choice without touching
  the user's settings. A missing, oversized or damaged file means "never chosen".

### 2. The request
- **Who**: the Revit add-in only (`BIMproxy.Revit/Updates/UpdateCheckService.cs`), on a background thread, never on
  Revit's main thread. The MCP server, which receives the AI's input, never has network code: no tool, argument or
  message can start a request. A repository rule test fails when any other file uses the network.
- **When**: one minute after Revit starts, then the add-in looks every hour whether 24 hours passed since the last
  answer; at once when the user turns it on or clicks "Check now". A failure (offline, proxy, GitHub down) is logged
  with its status code or exception type and retried at the next look.
- **What**: one HTTPS `GET https://api.github.com/repos/bimproxy/bimproxy-mcp/releases/latest`, a fixed constant.
  Headers: `User-Agent: BIMproxy` (no version, no system), `Accept: application/vnd.github+json`, the API version, and
  `If-None-Match` with the last entity tag (an unchanged answer is an empty `304`). GitHub allows 60 unauthenticated
  requests per hour per IP address: an office of more than 60 users behind one address may get a refusal (`403` or
  `429`) for some of them, which is only logged and retried an hour later. No cookie, no credentials to GitHub, redirects not followed,
  10 s timeout, the system proxy with the Windows sign-in it expects. Nothing about the user, the computer, Revit or the
  model is sent. GitHub sees what any HTTPS request shows: the IP address and the time.
- **Answer, untrusted**: at most 256 KiB, JSON depth 16. Only `tag_name`, `draft` and `prerelease` are read; a draft, a
  pre-release or a tag that is not `vMAJOR.MINOR.PATCH` is refused.
- **Link**: "See what's new" opens `https://github.com/bimproxy/bimproxy-mcp/releases/tag/v<version>` in the default
  browser: a constant prefix and the validated version. No address from the answer is ever used.
- **Nothing is downloaded or run.** The user downloads and runs the new setup themselves.

### 3. What the user sees
- The BIMproxy menu (ribbon button): "BIMproxy X is available", "See what's new and download", and "Later", which
  hides the notice for that version until a newer one exists. Settings still shows it.
- The ribbon button tooltip gets a line "Version X is available".
- A development build (`-dev`) counts as older than the release with the same number.

## Consequences
- Principle 3 becomes "zero outbound network, except the update notice the user turns on". README, SECURITY, install
  guides, the threat model and the website say so in these words.
- One more place to keep honest: the request is reviewed like a security change (fixed address, no data, rule test).
- A user who never turns it on still learns nothing; the website and the GitHub release notifications stay the other way.
