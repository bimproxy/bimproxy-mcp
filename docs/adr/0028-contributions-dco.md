# ADR 0028: contributions under the Developer Certificate of Origin

Status: accepted (2026-12-03). Supersedes the contribution terms (CLA) of ADR 0026.

## Context
ADR 0026 required a contributor licence agreement (CLA) so that the maintainer could relicense future versions. A CLA
needs a counterparty that can hold the granted rights; BIMproxy has no legal entity yet, and a CLA without one is weak
and deters contributors. The relicensing argument is also smaller than it looked: Apache-2.0 section 2 already grants
every recipient the right to prepare derivative works and to sublicense, so contributed code can ship in other
editions of BIMproxy, including commercial ones, with its notices kept.

## Decision
- External contributions are accepted under the [Developer Certificate of Origin 1.1](https://developercertificate.org/).
  Every commit of a pull request carries a `Signed-off-by` line (`git commit -s`).
- Contributions are licensed under Apache-2.0 (inbound = outbound, Apache-2.0 section 5). Contributors keep their
  copyright.
- A pull request is merged only when all its commits are signed off. The check runs on the public repository.

## Consequences
- Nothing to sign before a first contribution; `CONTRIBUTING.md` and the pull request template say how to sign off.
- The project cannot move the existing code to a more restrictive licence without the contributors' agreement.
  Versions already published stay under Apache-2.0 in any case.
- When a legal entity exists, a CLA can be added for new contributions in a new ADR.
