# Coding conventions

These rules complete `.editorconfig` and the analyzers (warnings are errors). When a review finds the same mistake
twice, a rule is added here.

## General

- C# latest, `Nullable` enabled, file-scoped namespaces, explicit `using` directives (no implicit usings), `System` first.
- XML documentation on every public and protected member (`CS1591` is an error).
- `sealed` by default. `internal` unless another assembly needs the type.
- No dead code, no commented-out code, no `TODO` without an issue number (`// TODO(#12): ...`).
- Culture is always explicit: `CultureInfo.InvariantCulture` for data, `StringComparison.Ordinal` for identifiers.
- `async` all the way in the server and transport, with `ConfigureAwait(false)` in libraries. Never `.Result` or `.Wait()`
  outside tests and the dev tool.
- Line endings LF, UTF-8 without BOM. PowerShell scripts are ASCII-only (Windows PowerShell 5.1 compatibility).

## Errors

- Expected failures (bad arguments, Revit busy, no document...) throw `BimproxyException` with a code from
  `ErrorCodes`, a message written by BIMproxy and an actionable **hint** for the AI.
- Messages never contain model text. Model text may only appear in `details`, which are untrusted.
- Anything else is a bug: it propagates to the dispatcher, which logs it with the call id and returns
  `internal_error`. Never catch `Exception` elsewhere, except at a process or Revit boundary with a
  `#pragma warning disable CA1031` and a justification comment.
- No empty `catch`. A `catch` that ignores an exception explains why in a comment.

## Contracts and tools

- One tool = one descriptor in `src/BIMproxy.Contracts/Tools/<Area>/<ToolName>.cs` (request record, result records,
  static descriptor class), registered in `ToolCatalog` and in `ContractsJsonContext`.
- Tool names: `snake_case` verb first (`list_levels`, `get_element`, `set_parameters`).
- Requests derive from `DocumentRequest`, `PagedDocumentRequest` or `WriteRequest`. Every property has a
  `[Description]` written for an AI: purpose, unit, default, limits.
- Everything sent to the AI is built by `EgressFilter` (Core/Privacy). Never create `ToolCallResult` or content
  blocks elsewhere, never serialize model text yourself (it throws), never put model text in messages or logs.
- Every `ModelText` has an explicit `DataClass` matching the descriptor's `modelFields`. In doubt, use the more
  protective class (`FreeText`, or an identity/person/location/file class), never `Technical`.
- Every string read from the model is a `ModelText` created by `ModelTextFactory`, and its JSON path is listed in
  the descriptor's `untrustedFields` (enforced by tests). Never concatenate model text into a sentence.
- Every write-request property whose string value ends up as model text in Revit (names, comments, parameter text
  values, descriptions, marks, sheet titles...) MUST be marked `[ModelTextInput]` (`BIMproxy.Contracts.Privacy`).
  `RevitWriteHandler` walks the request via `JsonTypeInfo` and rehydrates BIMproxy aliases only on `[ModelTextInput]`
  properties before `Plan`; technical identifiers (`documentId`, `idempotencyKey`, `modelVersion`, built-in names)
  MUST NOT carry `[ModelTextInput]`.
- Lengths in metres, project coordinates, rounded with `Quantities.RoundLength`. Units always declared in the envelope.
- Lists are always paginated with `Paginator`. Validate the window **before** collecting.
- Identifiers in logic are internal ones (`BuiltInCategory`, `BuiltInParameter`, `ForgeTypeId`, GUIDs), never display names.

## Revit code

- Revit API calls only inside a handler (or a `RevitExecutor` work item): never from another thread.
- `FilteredElementCollector` with quick filters first (`OfClass`, `OfCategory`, `WhereElementIsNotElementType`),
  scoped to a view when possible. Never collect the whole document and filter in LINQ.
- Project only the items of the requested page (lazy reading).
- One transaction per tool call, never one per element (writes: one `TransactionGroup` per AI action).
- `ElementId` values go through `RevitElements.ToInt64`; element references through `RevitElements.ToRef`.
- Version differences only in `Compatibility/`, behind a method; `#if REVIT20xx` nowhere else.
- No business logic in `BimproxyApplication` (composition root) nor in WPF code-behind (MVVM).

## Tests

- xUnit v3 + AwesomeAssertions. Test names describe behaviour: `Invalid_cursor_is_a_structured_error`.
- Every new public behaviour has tests, including edge cases (empty, limit, invalid, cancellation).
- No test that asserts nothing, no `Thread.Sleep`: wait on a signal with a timeout.
- Revit-dependent logic is tested by integration tests (`tests/BIMproxy.Revit.IntegrationTests`) against the generated
  test models; pure logic goes to `BIMproxy.Core` and is unit tested.

## Formatting

- `dotnet format whitespace BIMproxy.slnx --verify-no-changes` must pass. Do **not** run `dotnet format` without
  `whitespace` on the solution: it cannot load the Revit projects correctly and would remove valid `using`
  directives. Style rules are enforced by the build itself (`EnforceCodeStyleInBuild`).
