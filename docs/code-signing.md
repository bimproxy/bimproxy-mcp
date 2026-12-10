# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by
[SignPath Foundation](https://signpath.org).

## Status

Signing has been requested from SignPath Foundation and is not granted yet. BIMproxy 0.1.0, 0.2.0 and 0.3.0 are not
code-signed: Windows SmartScreen may warn about an unknown publisher, and Windows 11 Smart App Control, when on, blocks
them (the setup says so and stops before changing anything). The rules below are the ones that apply to a release as
soon as the request is accepted; this page will then say so, and the first signed release will be the next one.

## What is signed

Each BIMproxy release that is signed, published on [GitHub Releases](https://github.com/bimproxy/bimproxy-mcp/releases),
is built on GitHub Actions from the public source of this repository (`.github/workflows/release.yml`), then signed:

- the installer `bimproxy-<version>-setup.exe` and its uninstaller;
- BIMproxy's own programs and libraries (`BIMproxy*.exe`, `BIMproxy*.dll`): the Revit add-in, the OCR helper and the
  local server;
- the PowerShell scripts the installer runs (`install.ps1`, `uninstall.ps1`, `install-lib.ps1`,
  `restart-claude.ps1`).

Files made by other projects (the .NET runtime and the Microsoft libraries, which carry Microsoft's signature, and
other open source libraries listed in `THIRD-PARTY-NOTICES.txt`) are shipped as their authors publish them. They are
not signed with the BIMproxy certificate.

Only files built from this repository are signed. A file built on a personal computer is never signed. SignPath signs
a program only if it carries the product name BIMproxy and the version of the release. Every signing request is
approved by hand. The SHA-256 of each published file is in `SHA256SUMS.txt` next to it.

## How a release is made

1. The change is reviewed and merged into `main` of the development repository, then copied to this public
   repository by the maintainers; the public `main` is the source of every release.
2. The maintainer pushes the tag `vX.Y.Z` (equal to `VersionPrefix` in `Directory.Build.props`) in this repository.
3. `release.yml` runs on a GitHub-hosted runner of this repository: it tests the commit, builds the payload and uploads
   it, SignPath signs it (request 1, approved by hand), the setup is compiled from the signed payload and signed
   (request 2, approved by hand), and the signatures are checked.
4. The workflow opens a draft GitHub Release with the setup, the zip, `SHA256SUMS.txt` and `install-prompt.md`; the
   maintainer checks it and publishes it by hand.

Nothing in this path runs in the development repository. Until the SignPath project exists (repository variable
`SIGNPATH_ORGANIZATION_ID` empty), the same workflow builds the same files unsigned. A signed setup, once installed,
is not stopped by the Smart App Control check of `install.ps1`, which only refuses unsigned releases.

## Team roles

- Committers and reviewers: the maintainers of the [bimproxy GitHub organization](https://github.com/orgs/bimproxy/people).
  A change from outside the team is reviewed by a maintainer before it is merged.
- Approvers: the maintainers of the [bimproxy GitHub organization](https://github.com/orgs/bimproxy/people).

Every team member uses multi-factor authentication for GitHub and for SignPath.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user
or the person installing or operating it.

BIMproxy talks only to the AI client on your computer. The one network request it can make is the update notice: off
unless you turn it on in the installer or in the BIMproxy settings, it asks GitHub once a day for the number of the
latest version, and nothing else is sent (see [ADR 0029](adr/0029-update-notice.md) and
[data transparency](data-transparency.md)).

## Reporting a problem

If you believe a file signed for BIMproxy is malicious or was not built from this repository, report it privately as
described in [SECURITY.md](../SECURITY.md).
