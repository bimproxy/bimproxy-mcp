# ADR 0006: Tool contract model

Status: accepted (2026-11-26)

## Decision
- **Descriptor** per tool (`ToolDescriptor`): name, schema version, toolset, risk level, title, AI-facing description,
  request type, result type, untrusted fields, typical response size, MCP annotations. `ToolCatalog` lists them all;
  the MCP tool list and `docs/reference/tools/` are generated from it.
- **Risk levels** `Read`, `View`, `Write`, `Destructive`, `Script`, with default annotations
  (`ToolAnnotations.DefaultFor`). Read: readOnly + idempotent. View: not readOnly (temporary objects). Destructive and
  Script: destructive. `openWorld` is always false (no network). A descriptor may only be *more* cautious (tested).
- **Strict input schemas** generated from the request records (`JsonSchemaExporter`), `additionalProperties: false`,
  descriptions from `[Description]`. Unknown properties and wrong types are rejected (`invalid_arguments`).
- **Response envelope** `ToolResponse<T>`: `data`, `document`, `modelVersion`, `units`, `untrustedFields`, `warnings`.
  Compact JSON, one text content block (no duplicated `structuredContent`, to save context).
- **Errors** `{ "error": { code, message, hint, details, correlationId } }` with `isError: true`. Stable codes
  (`ErrorCodes`). Bugs become `internal_error` without internals; the correlation id points to the local logs.
- **Anonymization**: every model text also carries a data class and is rendered by the single egress filter
  (ADR 0016).
- **Untrusted content**: every string read from the model is a `ModelText` (truncated at 2000 characters with a
  marker), serialized as a plain string; its JSON path is declared in `untrustedFields` (tests enforce completeness).
  BIMproxy never concatenates model text into its own sentences; server instructions and tool descriptions tell the AI
  these fields are data.
- **Model version token** `{documentId}.{epoch}.{counter}`, counter incremented on every `DocumentChanged`.
  Returned by every response; checked on writes.
- **Idempotency**: `WriteRequest.idempotencyKey` (1-128 printable ASCII); without one, a key is derived from tool,
  canonical arguments and a 30 s window (`IdempotencyKeys.Derive`).
- **Write base** `WriteRequest`: `idempotencyKey`, `modelVersion`, `dryRun`, `confirm`.

## Consequences
Adding a tool never changes the server. Contract changes need a new tool version.
