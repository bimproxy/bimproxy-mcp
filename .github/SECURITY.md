# Security policy

## Supported versions

Only the latest release receives security fixes (currently 0.4.1), and the latest commit of `main`.
Update to the newest release before reporting.

## Reporting a vulnerability

Please **do not open a public issue**. Report vulnerabilities privately through GitHub private vulnerability reporting:
open the **Security** tab of the repository and click **Report a vulnerability**. Include the BIMproxy and Revit versions,
the impact and the steps to reproduce. Never attach customer models or real project data.

We acknowledge reports within 5 working days and agree on a disclosure date with the reporter.

## Scope

In scope:

- the BIMproxy server, the Revit add-in, the local pipe between them, and the installer and its scripts;
- the anonymization (data that should be aliased or masked reaches the AI client), the approvals and the audit journal;
- expert mode (C# scripts and dialog answers) when it is bypassed or runs without the user's consent;
- a way for model content (names, comments, parameters) to act as instructions that skip an approval.

Out of scope:

- what an AI client or an AI service does with the data BIMproxy returns to it;
- the contents of a script the user approved in expert mode: it can use the whole Revit API (see
  [ADR 0027](../docs/adr/0027-expert-mode.md));
- vulnerabilities of Revit, Windows or third-party components that are not caused by BIMproxy;
- an attacker who already runs code as the same Windows user.

## Security design

See [docs/security/threat-model.md](../docs/security/threat-model.md) and the ADRs in [docs/adr](../docs/adr). In short: no outbound network
(except the update notice, off unless the user turns it on: one fixed request to GitHub, ADR 0029),
a per-user named pipe protected by an ACL and a 256-bit session token, strict input validation, model content
treated as untrusted data, and a tamper-evident local audit journal.
