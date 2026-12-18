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
- Every descriptor declares its model fields with their class (`ToolDescriptor.ModelFields`), published in `docs/reference/tools/`.
- `ModelText.ToString()` never returns the value (no leak through logs or string formatting).

### 3. Rendering rules (Protected is the default level)
| Class | Protected | Strict | Open |
|---|---|---|---|
| ProjectIdentity, Person, Location, FilePath | typed alias (`PROJECT_1`, `PERSON_3`, `FILE_1`...), then propagated | alias | clear |
| Technical | clear, known sensitive values replaced inline | same (see the amendment of 2026-12-07: no field allow-list) | clear |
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
  (the AI already reads the free text there, with known values replaced). Amended 2026-12-12: the rule now covers text
  order, schedule and view filters, schedule row search and rename by find, and at Protected compares the aliased texts
  (see the threat model, "Text oracle").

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

## Amendment: egress tripwire and Strict correction (2026-12-07)

**The tripwire.** The filter relies on every model text being declared as a `ModelText` with a data class. A field declared
as a plain `string` by mistake used to escape it. After the second pass, `EgressTripwire` now scans the final JSON of a
response, at the Protected and Strict levels, when the alias table is not empty (`Success`, the JSON of `SuccessWithImage`,
`Failure`, `Error`; `ChainResult` calls it too, where it does nothing because the server table is empty; `ReplayStored`
replays a response that was already scanned).
- *What it visits*: every string token of the JSON, decoded by a JSON reader (an escaped character cannot hide a value), at
  any depth, including raw `JsonElement` payloads, and every property name (a dictionary key can carry a model value),
  except the names of the contract itself (the properties of the response type), which are never rewritten.
- *Exemption rule*: a string that is exactly one of the strings the renderer produced for this response (aliases, masks,
  `RevitUi` texts, already filtered texts, revealed aliases, texts after propagation, the filtered message and hint of an
  error) is left alone: the filter already decided for it. The set lives for one response only. Aliases revealed one-shot for
  the response are never replaced.
- *Repair instead of blocking.* The first plan said a match blocks the response. A blocking scan would refuse any response
  whose own English texts contain a word that is also a known value: the alias table holds every project identity value with
  no exception, and the default Revit templates fill project information with ordinary words (`Owner` as client name,
  `Project Name` as project name). A match is therefore replaced by its alias, exactly as propagation does, which keeps the
  confidentiality (the value never leaves) without breaking the tool.
- *A catch is a defect, never shown to the AI*: the filter instance counts the catches; the local log gets one line per
  property name (rate-limited) with the alias and never the value; nothing is added to the response. The leak test
  (`LeakTests`) fails when the counter is not zero after any tool response, naming the tool, except for a visible list of
  known findings. The tripwire is not an option and has no setting.
- *Fail closed*: if the tripwire itself throws, the response is replaced by the internal error.
- *Limits*: a model value equal to a text the filter rendered in clear in the same response (for example a `RevitUi` label)
  is exempt; a value that is not in the alias table is not seen (the tripwire does not look for personal data patterns in
  plain strings; the detectors stay where they are).

**Correction.** Section 3 announced, for the Technical class at Strict, "same (+ field allow-list)". No field allow-list ever
existed in the code: at Strict the only difference with Protected, in what the filter renders, is that `FreeText` is masked (a few tools also refuse at
Strict: sheet captures, `contains` and `startsWith` filters on text, comparisons on free text in a chain). The table is corrected. A field allow-list is **not** built: no closed world by
default (decided on 2026-12-07); it may come later as an option of the Strict level if a firm asks for it.

## Amendment: plain string fields, the folder alias is user text (2026-12-08)

An earlier review listed the response fields declared as a plain `string` whose name suggests a text of the model or of the user.
Each one was read in its handler. **Three places needed a class; everything else is safe and stays a plain string.** This
table is the reference for the next audit.

| Field (tools) | What the handler puts in it | Verdict |
|---|---|---|
| `parameter` (`renumber`, `create_schedule`, `get_schedule_definition`) | A built-in parameter name, or null | Safe |
| `parameter` of the value changes of `apply_parameter_table` and `ValueChange.field` of every write | The canonical id of `ElementParameterResolver` (built-in name, shared GUID, `param:<id>`) | Safe |
| `errors[].parameter` of `apply_parameter_table` | The key the AI sent in `values`, after alias rehydration | **Fixed**: `ModelText`, class `Technical` |
| `category`, `byCategory[].category` (`analyze_mep_network`, `create_direct_shape`, `find_annotation_gaps`, `tag_elements`) | `BuiltInCategory.ToString()`, `unknown`, null or empty | Safe |
| `group` (`check_naming`, `list_parameter_definitions`) | A built-in category name, or the vocabulary name / type id of a parameter group | Safe |
| `target` (`get_project_rules`, `manage_groups`) | A closed list checked at load, or a constant kind | Safe |
| `folder` (`checkpoint`, `export`, `list_family_files`, `save_document`), `alias` (`list_export_settings`) | The alias of an allowed folder, typed by the user or derived from the name of the folder | **Fixed**: `ModelText`, class `Technical` |
| `fields`, `unchanged` (`set_project_info`) | Constant keys | Safe |
| `detail` (`find_mep_issues`) | Constant sentences | Safe |
| `problem`, `fixHint` (`qa_check`) | Constant codes and sentences (the texts of the model are in `detail`, a `ModelText`) | Safe |
| `notes` (`execute_csharp`), `masked[]` (`capture_*`), `reasons` (`check_naming`) | Constants of BIMproxy | Safe |
| `layout` (`list_rebar`), `location` (`get_room_boundaries`), `section` (`get_panel_schedule`, `get_view_settings`) | A mapped enum or constants | Safe |
| `notFound[]` (`get_element`) | The id or `uniqueId` exactly as the AI sent it, never rehydrated | Safe (a test fixes it) |
| `naming[].viewType` of `get_project_rules` | A free text of the user's rules file, read without validation | **Fixed**: `ModelText?`, class `Technical` |

**The alias of a folder is user text and has the class `Technical`.** It is the only name the AI sees of a folder, but the
default alias used to be the name of the folder, so a folder named after a client or a project left in clear. Rendered as
`Technical`, an alias that contains a known value of the model is sent with that value replaced by its own alias
(`Dupont-Tour-A` becomes `CLIENT_1-Tour-A`), identically on every call; an alias without a known value is sent as it is.
The same applies to the folder alias echoed in the responses of `checkpoint`, `save_document`, `export`,
`list_family_files` and `list_export_settings`. Errors and hints that list the allowed aliases already go through the
filter of messages (technical text), so they are rendered the same way.

**Lookup order.** A handler never compares the alias of a request itself: it calls `AllowedFolders.Find` (or `Resolve`)
with the egress filter of the call. The alias is looked up as sent first; failing that, as the AI received it, after
`AliasRehydrator.RehydrateText`. The real alias therefore wins when a real alias equals the rendering of another one.
An alias that matches nothing is refused with `folder_not_allowed`. The folder echoed in a response is built from the
folder found (its real alias, then rendered), never from the string of the request.

**Default alias.** `FilesSettings.DeriveAlias` gives a newly added folder the alias `folder` (`folder2`, ...), unless the
name of the folder is a generic word (`exports`, `export`, `families`, `familles`, `family`, `pdf`, `dwg`, `ifc`, `images`,
`checkpoints`, `sauvegardes`, `models`, `maquettes`, `links`, `liens`, `documents`, `BIMproxy`; compared without case),
which is kept as it is. Aliases already saved are not touched.

**Limit that remains.** The alias is the user's own choice: an alias the user typed, with a name that is not a known value
of the model (a project name never entered in Project Information, for instance), is sent as typed. Only the default is
neutral.

## Amendment: the name of a room, an area or a space in `get_element` is free text (2026-12-08)

The leak inventory found that `get_element` returned `elements[].name` as `Technical` for every element. For a room, an
area or a space the name is text the user typed and can hold a personal name ("Bureau Dupont"), as the room tools already
treat it. **Decision:** when the element is a room, an area or a space (`OST_Rooms`, `OST_Areas`,
`OST_MEPSpaces`), `elements[].name` has the class `FreeText` (`ElementNameClass.For`): an alias at Protected, masked at
Strict, and the alias the AI sends back is rehydrated as for the room tools. Every other name field of the inventory
(walls, types, levels, categories, other elements) stays `Technical`, by design: they are names of the library or of the
standard, not typed per project. The descriptor declares the path `data.elements[].name` as `FreeText`, the strictest of
the two classes it can carry.

## Amendment: the level is chosen in the window and applies at the next Revit start (2026-12-09)

Until now the level was set by editing `settings.json` by hand. **Decision:** the Settings page has a Privacy selector with
three choices, Protected (the default), Strict and Open. Protected and Strict are one click. Open shows a confirmation that
says what it means (nothing is masked, real names go to the AI provider), whose default button keeps the protection; only
the confirmation writes `privacyLevel: open` and `openConfirmed: true`, and leaving Open removes `openConfirmed`. The panel
writes through `BimproxySettingsStore.RequestPrivacyLevel` (atomic save of the same file). Nothing else calls it: no tool,
no dev path in Release; the self-protection of `execute_csharp` puts back a level a script changed. Every change is an audit
entry of the tool `privacy_level` (the Windows user, from, to, time, and the level the session runs with).

**It applies at the next Revit start, not live.** The level of a session never changes, so `EgressFilterFactory.Level` stays
fixed and `BimproxySettingsStore.Current.PrivacyLevel` is the level that runs; the level written in the file is
`RequestedPrivacyLevel`, and every save writes that one. Why not live: (1) a call reads its filter at several points (the
handler, the error path, the document and file helpers), so a switch to a less protective level during a call could give
one call two levels; making each call keep the level it started with needs a level carried through every one of those
paths, which is more surface than this change is worth; (2) the AI holds aliases from earlier in its conversation, and
at Open aliases are no longer rehydrated, so a live switch would leave it sending aliases Revit does not resolve; (3) a
restart keeps the rule simple to state and to audit: one level per session, shown in the window under the selector with the
level chosen for the next start. Alias tables are not touched by a level switch. If a live switch is wanted later, it must
keep the level of a call in flight and never lower the protection of that call.

**No lock.** The enterprise policy of this ADR ("minimum level") is still planned and no mechanism exists, so the selector is
never disabled by a policy.

## Amendment: elements of linked models (2026-12-13)

Read tools can read a loaded Revit link through the host (`linkInstanceId`). **Decision:** a link adds no new path to the AI.
Its elements go through the egress filter of the host project, with the data classes the tool already declares. Before the
first read, the harvest registers, in the alias table of the host, the same values for every loaded link as for the host
(Project Information, sheet people, revision parties, file names, workset owners, central path), once per link and session.
A value of a link is therefore aliased, propagated and masked like a value of the host. The new response fields are link
instance ids (numbers). Links are read-only: a tool without `linkInstanceId` refuses it.
