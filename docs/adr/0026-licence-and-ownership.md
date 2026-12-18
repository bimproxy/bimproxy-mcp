# ADR 0026: licence and ownership

Status: accepted (maintainer decision). The contribution terms (CLA) are superseded by ADR 0028 (DCO).

## Context
BIMproxy is about to become public. Before any publication the licence, the copyright holder and the governance of
contributions must be fixed, because they are hard to change afterwards. The maintainer works under a pseudonym.

## Decision
**Licence: Apache License 2.0** for all the source code. Reasons: permissive (companies can use and embed it without
conditions on their own code), explicit patent grant from every contributor, accepted by enterprise legal
departments, and the same family as the .NET ecosystem the project is built on. The `LICENSE` file is the official
unmodified text. Every source file we own starts with `Copyright 2026 The BIMproxy Authors` and
`SPDX-License-Identifier: Apache-2.0` (a test of `RepositoryRulesTests` fails otherwise).

**Copyright holder: "The BIMproxy Authors"**, listed in `AUTHORS`. The maintainer publishes under a pseudonym; no real
name appears in the repository. The `NOTICE` file carries the copyright line and the project addresses, and ships in
every package next to `LICENSE`.

**Proofs of origin**: the signed Git history of the repository and the control of the GitHub account and of the
bimproxy.com domain. They are the evidence that the maintainer wrote the code.

**Contributions**: external contributions are accepted under the Developer Certificate of Origin and the
Apache-2.0 licence (inbound = outbound), see ADR 0028. This replaces the CLA first chosen here.

**Third-party code**: code adapted from another project keeps its original licence. It is listed in `NOTICE` by the
maintainer, and the pull request names the source file and the adaptation.

**Name**: "BIMproxy" is not a registered trademark yet. Registration is planned later, ideally through a legal
entity. Until then `docs/trademarks.md` states how the name may be used: the licence grants no right on the name or the
logo (Apache-2.0 section 6), a derived project uses another name, "based on BIMproxy" and "compatible with BIMproxy"
are allowed, and no registered-trademark claim is made.

**Package**: the installers and the zip ship `LICENSE` and `NOTICE`; the former beta evaluation licence text is
removed. The first public version is 0.1.0 (pre-1.0; "beta" describes the product stage, not a different licence).

## Consequences
- A contributor signs off each commit (DCO, ADR 0028); nothing is signed beforehand.
- Dependencies must stay compatible with Apache-2.0 (ADR 0001).
- A legal entity can later take over the name; this ADR will be updated then.
