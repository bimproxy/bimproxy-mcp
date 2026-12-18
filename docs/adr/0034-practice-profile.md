# ADR 0034: the practice profile (charter)

Status: accepted (2026-12-08). Extends ADR 0023 (project rules) and ADR 0031 (verification after every write).
The decision of 2026-12-07 applies: the verification report informs, it never cancels a write.

## Context
A firm has a charter: the wall types one may use, the view templates, the names. `bimproxy.rules.json` (version 1, ADR 0023)
only carries naming rules, required parameters and a free guidance text, and nothing checks a write against it. An AI that
reads the guidance can still draw with a type the office does not use, and nobody tells it.

## Decision

### 1. Three levels, one result
The practice profile is read from up to three places, from the most general to the most specific:
1. **the machine policy** (settings the IT or the BIM manager pushes to the machine: not built yet);
2. **the firm file**, one rules file for the whole office, found through `IFirmRulesLocator` (this ADR gives the interface
   and a locator that finds nothing; the real one comes later);
3. **the project file**, `bimproxy.rules.json` next to the model (as today).

This ADR builds levels 2 and 3 and their merge. A charter is optional: with no charter, nothing changes.

### 2. Version 2 of the rules file
`version` accepts 1 and 2. Version 2 adds two optional lists:
- `allowedTypes`: entries `{ "category": "OST_Walls", "names": [...], "pattern": "^...$" }`. A type is allowed when its name
  equals a name of the list (any letter case) or matches the pattern (whole name; the regular expression has the same
  100 ms limit as naming patterns, and a timeout counts as "not allowed"). A category with no entry is not restricted.
  At most 50 entries and 200 names per entry. The category is a built-in id or a name.
- `allowedViewTemplates`: `{ "names": [...], "pattern": "..." }`, the same matching. Stored and returned in this version;
  no rule checks it yet.

A version 1 file loads exactly as before. The two lists in a version 1 file are an error (they need `"version": 2`). Unknown
properties are still errors. Families (`load_family`) are out of this version: types only.

### 3. Merge of the two files
Firm rules first, then project rules. Naming and required parameters: concatenated, firm first. Allowed types: for a
category present in both, the project entry **replaces** the firm entry (the project may be stricter or wider: the project
file belongs to the project team). Allowed view templates: the project object replaces the firm object. Guidance: both,
firm first. An invalid file makes the whole result invalid (its errors are reported, the other file is not applied alone).
`get_project_rules` returns the merged rules and, for each list, its `source`: `project`, `firm` or `both`.

### 4. What the charter does
- **It informs at every write.** The code `off_charter` (ADR 0031, amended) reports the elements a write created, or whose type
  it changed, that use a type outside the charter. The text names no type, only element ids; the AI reads
  `get_project_rules` for the list. The write is kept (the report informs).
- **It asks before a type is created outside the charter.** `manage_types` `duplicate` or `rename` to a name the charter
  does not list for that category answers `confirmation_required` (the message gives the name); `confirm: true`, or an approval
  in Revit, lets it through. This goes through `WriteImpact` and `WritePolicy.Decide`, like the other confirmations.
- **It is visible on demand.** `check_naming` (kind `types`) also lists the types in use that the charter does not allow, with
  the reason `off_charter`.

### 5. Privacy
Type names, template names and patterns come from a file written by the user: they are model text in every response
(data class free text, aliased when the project uses anonymization), and the issue text of `off_charter` names no type.
Nothing leaves the machine: the files are read locally.

## What is left
The machine policy (level 1), the real `IFirmRulesLocator` (where the firm file lives, how it is deployed), and the settings
that go with them. `IFirmRulesLocator.FindFirmRulesFile()` returns a file path or null; the provider reads and caches it
like the project file.

## Consequences
- One optional contract addition on `get_project_rules` (the two lists and the sources) and one code in the closed list of `check`.
- A charter costs one dictionary lookup per touched element; without a charter, nothing is read.
- The charter is advice backed by a check, not a lock: an AI or a user can still use another type (after confirmation when
  creating it). That is intended (the report informs).

## Alternatives considered
- **Block a write that uses an off-charter type.** Rejected: the report informs; a tool that refuses on its own
  judgement is not predictable, and a firm may need one exception.
- **Store the charter in the model** (shared parameter or extensible storage). Rejected: it would travel with the file to the
  clients and partners, and changing it would need a write to the model; a file next to the model (or the firm file) is
  read-only for the AI and under the control of the people who own the rules.
- **A new tool to set the charter.** Rejected: the AI must not edit the rules that bind it; the file is edited by the user.
