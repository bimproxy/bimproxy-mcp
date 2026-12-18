# ADR 0036: project standards: toolset, data classes of names, size gate of tool definitions

Status: accepted (2026-12-17), implemented in 0.4.0; decisions accepted by the maintainer (2026-12-09).
The size gate of section 4 is `tests/BIMproxy.Server.Tests/ToolDefinitionSizeTests.cs`. Extends ADR 0016
(anonymization), ADR 0022 (optional tools), ADR 0025 (full coverage conventions).

## Context
The standards of a project are what an office sets once in its template and expects everywhere: materials with
their hatches and assets, fill patterns, line patterns and line styles, object styles, text, dimension and filled
region types. Until 0.3 BIMproxy handled materials partly, line styles fully, and nothing else: no tool could list
or create a fill pattern, so the pattern of a material could only be copied from another material by its id.

Coverage of these domains adds tools and arguments. Three questions must have one answer before the first of them
is written: where the tools go, how the names they return are classified, and how much the tool definitions may
grow.

## Decision

### 1. A toolset `styles`
A new optional toolset `styles` holds the standards that are not materials: fill patterns, line patterns and line
styles, object styles, annotation types, and the transfer of standards between documents. `list_line_styles` and
`manage_line_styles` move into it from `annotation`. Their names, schemas and behaviour do not change, and a call
is unaffected, because an optional tool is called by its name through `run_tool` or `run_write_tool`.

Materials, their assets and the layers of compound types stay in `materials`.

Every `manage_*` tool of `styles` that edits several named standards takes `operations` (one transaction, one
undo, the first failing operation cancels everything and the error gives its index), as `manage_line_styles` does.

### 2. Names of standards are `Technical`
The rule of ADR 0016 is applied without exception: `Technical` is the class of the name by which Revit designates
an object in its lists. It covers the name of a material, a material class, an appearance, thermal or structural
asset, a fill pattern, a line pattern, a line style, an object style category or subcategory (the layer names of a
CAD file included), a text, dimension or filled region type, and the description line of a pattern in a `.pat`
file. A `Technical` text is shown in clear at the three privacy levels, and every value known as sensitive is
replaced inside it by its alias.

No pseudonym is given to these names. An alias has no order and no pattern, the alias table would replace common
words everywhere, and an AI must be able to write back a name it has read.

What is not a designator keeps its class: the identity values of a material (description, comments, manufacturer,
model, mark, URL, keynote) are `FreeText`, read through the parameter reader as before; a texture file, a `.pat`
file and a family file are `FilePath`, returned as a folder alias and a relative path, never as a full path. The
values of a colour legend built from a parameter keep the class of that parameter.

### 3. What "verified" means for a standards write
The report of ADR 0031 (`check`) examines geometry and the warnings Revit raised. A write that changes a pattern or
a material touches no geometry, so its `check` only carries Revit's warnings. For these writes the proof is
elsewhere: **the response is built from what Revit holds after the write, read again, never from the request.** A
value that Revit did not take is therefore visible in the response, and the tool adds the warning
`value_not_applied` naming the field. The report still never cancels the write.

A change to a type, a material, a pattern or a style counts the instances that follow it: that number is compared
with the confirmation threshold, not the number of standards changed.

### 4. Size gate of tool definitions
New tools are optional, so they cost nothing until the AI asks for one. What can regress is fixed here:

| What | Limit |
|---|---|
| `tools/list` (the core tools, sent with every conversation) | No growth: the existing cap and the number of core tools do not move |
| Listed definition of `query_elements` | Its existing cap; a new filter is described only in the full schema |
| Server instructions | No growth |
| Answer of `describe_capabilities` with no argument | The size measured when this ADR is accepted, + 12 % for the 0.4 release |
| Full definition of one tool (description and input schema) | A new tool: 6,000 characters. An existing tool: its size + 10 %, never above 8,500 |
| First turn of a conversation on the reference counting task | + 1 %, measured once per release |

The first three limits are tests that exist. The fourth and the fifth are two new unit tests over the whole
catalog; the baseline of each existing tool is in the test. A change that needs more than a
limit asks before it writes the tool.

## Consequences
- One `describe_capabilities` call with `toolset` = `styles` shows every standard of a project.
- `manage_materials`, already the largest tool, cannot absorb the depth of assets: structural, thermal and
  appearance values in depth go to a separate tool of the `materials` toolset; the short operations of
  `manage_materials` stay and keep working.
- The response of a standards write is larger than an echo of the request would be; it is the price of the proof.

## Rejected options
- **A pseudonymized class for names of materials and patterns**: unusable, for the reasons of section 2.
- **Per-operation read-back inside the `check` report**: it would open the closed list of codes of ADR 0031 to
  every tool. The response already is the read-back.
- **Putting the new tools in `annotation` and `materials` only**: object styles and fill patterns are neither, and
  the AI would look for them in two places.
