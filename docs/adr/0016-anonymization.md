# ADR 0016: Anonymization by default and single egress point

Status: accepted (2026-11-26). Security-sensitive.

## Context
The product owner made anonymization a first-class, default-on feature (privacy by design and by default, GDPR art. 25).
The design must make it possible without redesign; it is active from the first usable version.

## Decision

### 1. Single egress point
- `BIMproxy.Core.Privacy.EgressFilter` is the only component that builds MCP content (`ToolCallResult`,
  `ContentBlock`). Tool results (`Success`), expected errors (`Failure`), bugs (`InternalError`) all go through it;
  resources, prompts, progress, elicitation texts, images and script output will be added to it, nowhere else.
- Enforced twice: an architecture test (`RepositoryRulesTests.Content_sent_to_the_ai_is_built_only_by_the_egress_filter`)
  forbids creating MCP content elsewhere; and the `ModelText` JSON converter **throws** unless the egress filter is
  serializing (ambient renderer): model text cannot reach any JSON output without being filtered (fail-closed).
- The server process has its own filter (`EgressFilter.ForServer()`, Strict, empty table) for its few constant errors;
  it never sees model text in clear because the add-in has already filtered it.
- Error messages and hints are BIMproxy constants; known sensitive values are still replaced in them (defence in depth).
  Model-derived error details are `ModelText` and are rendered like any field.

### 2. Classification in the contracts
- `DataClass`: `FreeText` (default, most protective for text), `Technical`, `Geometry`, `ProjectIdentity`, `Person`,
  `Location`, `FilePath`, `RevitUi` (labels of built-in parameters and names of built-in categories, Revit interface text that is never aliased, so a sensitive value contained in a label cannot rewrite it; shared and project parameter names stay `Technical`). Every `ModelText` carries its class; `ModelTextFactory.Create` requires it (no default).
- Every descriptor declares its model fields with their class (`ToolDescriptor.ModelFields`), published in `docs/tools.md`.
- `ModelText.ToString()` never returns the value (no leak through logs or string formatting).

### 3. Rendering rules (Protected is the default level)
| Class | Protected | Strict | Open |
|---|---|---|---|
| ProjectIdentity, Person, Location, FilePath | typed alias (`PROJECT_1`, `PERSON_3`, `FILE_1`...), then propagated | alias | clear |
| Technical | clear, known sensitive values replaced inline | same (+ field allow-list) | clear |
| RevitUi | clear, never replaced | clear | clear |
| FreeText | known values replaced inline (+ pattern detectors) | `[MASKED:FreeText:<length>]` | clear |
| any, on failure | `[MASKED:<class>:<length>]` | same | clear |

- Aliases are stable per project, case- and accent-insensitive (`Société Générale` = `SOCIETE GENERALE`).
- Two passes per response: the first registers every sensitive value of the response, the second renders, so a
  value is propagated to every field whatever the JSON order.
- **Collisions**: a real text containing an alias-shaped token (`PERSON_1`) gets an alias of its own (`TEXT_1`).
  Hence every alias-shaped token sent to the AI was issued by BIMproxy, and rewriting is unambiguous.
- **Rewriting on write** (`AliasTable.Rehydrate`, used by every write tool): replaces aliases inside any text; an unknown or
  invented alias is refused with `unknown_alias`.
- Every response carries `privacy` (`protected`, `strict`, `open`); server instructions and tool descriptions explain aliases.
- Alias categories are in English (`CLIENT`, `PROJECT`, `PERSON`, `COMPANY`, `ADDRESS`, `LOCATION`, `PATH`, `FILE`,
  `EMAIL`, `PHONE`, `TEXT`) to match the English contracts; confirmed by the product owner on 2026-11-26.

### 4. What is delivered
- Egress filter, classification, in-memory alias table, propagation, collision handling, rehydration, masks, `privacy` stamp, architecture and leak unit tests.
- Per-project alias tables (`Document.CreationGUID` key) encrypted with DPAPI for the Windows user, debounced atomic saves, `.corrupt` recovery, purge; egress filter per project (`IEgressFilterFactory`); harvest of Project Information, Revit user, Windows user, machine name and profile path; privacy level from `settings.json` (`open` needs `openConfirmed`); level in the audit entry.
- Aho-Corasick matcher cached per table version; personal-data detectors with checksums (e-mail, phone, URL, IBAN, SIRET/SIREN, social security numbers, postal addresses and codes) run in the egress filter on Technical and FreeText values (spans become sensitive values of the table, replaced in every field; a detector timeout masks the value); user and enterprise dictionaries; Strict allow-list and Open with warning.
- A blocking CI leak test over every tool of the catalog (canary values in every model text field, Protected and Strict, undeclared model fields fail), and a canary pass in Revit over every argument-free tool; the "What the AI sees" preview and the level indicator.
- Captures with annotations, texts, tags, title blocks, raster images and imported CAD hidden; local OCR check (`Windows.Media.Ocr`), blur or block.
- Rehydration in every write tool; one-off reveal from the BIMproxy window, journaled.
- Planned: enterprise policy (minimum level, common dictionaries, reveal lock).

## Consequences
- A response is serialized twice (negligible against Revit API time; measured with the benchmarks).
- OCR requires a Windows SDK target framework for the add-in (`net10.0-windows10.0.19041`) or a WinRT projection,
  and the OCR language packs installed on Windows (French/English): verified.
- Limits (documented in the threat model and data-transparency): geometry stays visible; BIMproxy does not control what
  the user types to the AI; free-text detection is never perfect (Strict and dictionaries reduce the risk); for very
  sensitive projects, recommend a local AI.

## Amendment: anonymization hardening (foundation audit, 2026-11-30)

Decisions taken after the audit of the foundation; none weakens a rule above.

- **Alias token grammar.** On write, only `Aliases.AliasPattern` (the whitelisted categories, `_` then a number without
  leading zero) is an alias, a `\` before it escapes it. Real names such as `LEVEL_1`, `WALL_01` or `A_1` are never
  rewritten and never refused. Query criteria and read filters use the same rehydrator (`AliasRehydrator.RehydrateText`).
- **Word boundaries.** A sensitive term matches only as a whole word: a letter or a digit (Unicode aware) next to the
  edge of the match, when that edge is itself a letter or a digit, means no match ("Ann" is not found in "Channel").
  Terms of one or two characters are therefore kept (matched as whole words) instead of dropped; the user dictionary still
  rejects lines shorter than three characters.
- **Normalization for matching.** Besides case and accents: compatibility forms (full-width letters, ligatures, NFKD),
  no-break and other Unicode spaces to a space, zero-width characters, soft hyphen and bidirectional marks dropped,
  dash and apostrophe variants unified, and the letters that do not decompose (ł ø ß æ œ đ ð þ ı) transliterated.
- **Keys and first spelling.** Aliases are keyed by the normalized value (so `Société`, `SOCIETE` and `societe` share one
  alias) and the alias restores the first spelling BIMproxy saw: a write that uses the alias gets that spelling, not the
  spelling of a later reading.
- **Length limit after anonymization.** `ModelTextFactory` keeps the full value and records the limit; the egress filter
  cuts the rendered text, so a value (e-mail, term) split by the cut is replaced before it.
- **Errors.** Message and hint go through the same detectors and known-value replacement as technical text, and drive
  letter and UNC paths are masked (`[MASKED:FilePath:<length>]`). Details of an error raised before the call resolved a
  document are masked entirely (no alias table of an earlier call is trusted).
- **Logs and journal.** The add-in log writes the exception type only (like the server log), never messages or stack
  traces. The audit journal stores the alias of the document title (`FILE_n`), never the title; the journal exports
  never contain it.
- **Query oracle.** In Strict, free text is masked, so `contains` and `startsWith` filters (substring probes of masked text,
  recoverable character by character) are refused with `invalid_arguments`. Residual risk, accepted and listed in the threat
  model: `eq` with a complete guessed value still confirms the guess, and at Protected substring filters stay available
  (the AI already reads the free text there, with known values replaced).

## Amendment: hardening (2026-12-01)

Only adds protection; no rule above is weakened and no contract changes.

1. **More sensitive values harvested.** Besides Project Information: the people fields of every sheet title block (drawn,
   checked, designed, approved by: `PERSON`), revisions (`Issued by` / `Issued to`: `COMPANY` when the company detector
   matches, else `PERSON`), the workset owners and the central model path of a workshared document (`PERSON`, `PATH`; the
   user folder of the path is a `PERSON`), and the file names, with and without extension, of Revit links, CAD links and
   image types (`FILE`). Same moments as before: on open, and on `DocumentChanged` for the touched elements only.
2. **Person and company detectors** (`NameDetector`, part of `PiiDetector`, run where the other detectors run). One linear
   pass over tokens, no regular expression, so no timeout case. Company: a legal form (SARL, SAS, SASU, SA, SCI, EURL, SNC,
   SCOP, GIE, GmbH, AG, Ltd, Limited, LLC, LLP, Inc, Corp, BV, NV, SPRL, SRL, SpA, with or without dots) next to 1 to 5
   capitalized words. Person: an honorific followed by capitalized words; a first name of an embedded list next to a
   capitalized surname (`Jean Martin`, `MARTIN Jean`); capitalized words after `par`, `by`, `de la part de`, `contact`,
   `responsable`, `chef de projet`, `architecte`, `client`, `maître d'ouvrage`, `MOA`, `MOE`. No list of surnames. Embedded
   resources (`Privacy/Data`): first names (normalized like the matcher; a first name that is also a common word only
   matches next to a surname) and a stop list of building vocabulary, Revit category and family words, months, days and legal
   forms, so that architecture text is left alone. A short acronym after a context word (`by IFC`) is not a name.
3. **Captures.** Generic model instances whose family draws text are hidden (`genericModelsWithText` in `masked`): model
   text elements live inside families, so the families of the generic models are opened once (`EditFamily`, outside any
   transaction, cached five minutes) and those with model text are hidden; a family that cannot be checked (in-place family,
   open failure, 10 s budget) is treated as carrying text (fail-closed). The OCR helper reads each image at its own scale,
   upscaled (twice, limited by the engine's maximum size) and rotated by 90 and 270 degrees; boxes are mapped back to the
   original image, so the redaction hits the right pixels.
4. **Leak-rate harness.** `LeakRateTests` runs a red-team corpus of invented French and English texts (at least 300
   sensitive, at least 150 clean) through the egress filter at Protected with an empty alias table, so only the detectors
   work. Gates: recall at least 95 % for e-mail, phone, IBAN and address, at least 85 % for person and company; at most 3 %
   of clean strings changed. The table is printed by the test and written to `leak-rate-report.txt`.
