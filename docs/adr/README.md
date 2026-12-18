# Architecture decision records

One record per decision, numbered in the order they were taken. A later record that changes an earlier one says so in
its status line.

| ADR | Decision |
|---|---|
| [0001](0001-target-frameworks.md) | Target frameworks and supported Revit versions |
| [0002](0002-revit-api-references.md) | Revit API references |
| [0003](0003-architecture.md) | Solution architecture and dependency rules |
| [0004](0004-ipc-transport.md) | IPC transport |
| [0005](0005-revit-execution-queue.md) | Revit execution queue |
| [0006](0006-tool-contract-model.md) | Tool contract model |
| [0007](0007-permissions-thresholds.md) | Permissions, thresholds and confirmations |
| [0008](0008-undo-strategy.md) | Undo strategy |
| [0009](0009-audit-journal.md) | Audit journal |
| [0010](0010-dependency-isolation.md) | Dependency isolation inside Revit |
| [0011](0011-revit-integration-tests.md) | Integration tests in Revit |
| [0012](0012-toolsets.md) | Toolsets on demand |
| [0013](0013-serialization.md) | Serialization |
| [0014](0014-revit-compatibility-layer.md) | Revit compatibility layer |
| [0015](0015-ci-and-branching.md) | CI, branching and generated documentation |
| [0016](0016-anonymization.md) | Anonymization by default and single egress point |
| [0017](0017-language-independence.md) | Language independence for categories and parameters |
| [0018](0018-coordinate-frames.md) | Coordinate frames and geometry summaries |
| [0019](0019-vision.md) | Vision (images of the model sent to the AI) |
| [0020](0020-write-pipeline.md) | Write pipeline |
| [0021](0021-live-view.md) | Live view of the elements touched by the AI |
| [0022](0022-optional-tools-gateway.md) | Optional tools reachable in one conversation (gateway) |
| [0023](0023-resources-prompts-rules.md) | MCP resources, prompts and project rules |
| [0024](0024-ai-evaluations.md) | AI evaluations |
| [0025](0025-full-coverage-conventions.md) | Full Revit coverage, conventions for every new tool |
| [0026](0026-licence-and-ownership.md) | Licence and ownership |
| [0027](0027-expert-mode.md) | Expert mode (free C# scripts and answers to Revit dialogs) |
| [0028](0028-contributions-dco.md) | Contributions under the Developer Certificate of Origin |
| [0029](0029-update-notice.md) | Update notice, off unless the user turns it on |
| [0030](0030-server-side-chaining.md) | Server-side chaining of reads |
| [0031](0031-post-write-verification.md) | Verification after every write |
| [0032](0032-pending-changes.md) | Pending changes of the AI, kept or undone together |
| [0033](0033-geometric-references.md) | Geometric references (a point given as "grid B / 2", not as coordinates) |
| [0034](0034-practice-profile.md) | The practice profile (charter) |
| [0035](0035-public-bench.md) | Public bench: protocol, levels and comparison rules |
| [0036](0036-project-standards.md) | Project standards: toolset, data classes of names, size gate of tool definitions |
| [0037](0037-modelling-writes.md) | Modelling: warnings, own elements, scripts and modules, task report |
| [0038](0038-central-model-actions.md) | Central model actions (reload latest, relinquish, synchronize) |
