# Published JSON schemas

Versioned JSON schemas of the files users write:

- `bimproxy.rules.schema.json`: optional project rules (naming rules, required parameters, guidance), with a commented
  example in `bimproxy.rules.example.json`. See [ADR 0023](../../adr/0023-resources-prompts-rules.md).
  Version 2 adds the optional **practice charter**: `allowedTypes` (the types a category allows, by name or pattern) and
  `allowedViewTemplates`. A version 1 file still works unchanged; with no charter nothing changes. See
  [ADR 0034](../../adr/0034-practice-profile.md).

Tool input schemas are not stored here: they are generated from the contracts (see [docs/reference/tools](../tools/README.md)).
