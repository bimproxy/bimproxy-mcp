# ADR 0013: Serialization

Status: accepted (2026-11-26)

## Decision
`System.Text.Json` with **source generation** everywhere (`ContractsJsonContext`, `AuditJsonContext`, dev contexts):
no reflection-based serialization at run time, deterministic property order (used by the audit hash chain).
Options: camelCase, nulls omitted, no comments, no trailing commas, unknown members rejected, `MaxDepth` 32.
`ModelText` has a dedicated converter (plain string). Numbers are rounded before serialization (`Quantities`).

## Consequences
Every DTO must be registered in its context; a contract test enforces it for tool requests and responses.
