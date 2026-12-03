# ADR 0017: Language independence for categories and parameters

Status: accepted (2026-11-26).

## Context
Revit localizes every built-in category and parameter display name to the language of the running installation
(`Walls` in English, `Murs` in French, `Wände` in German). An AI client may prompt in English, French, or using
internal identifiers regardless of the Revit UI language, and BIMproxy logic must never depend on localized strings.

## Decision

### 1. Stable identifiers everywhere, localized names as companion data
- Contract references carry the stable internal id alongside the localized display name (`DataClass.Technical`):
  - `CategoryRef(string BuiltIn, ModelText Name)` (e.g. `OST_Walls`, `"Walls"` / `"Murs"`)
  - `ParameterRef(string? BuiltIn, string? SharedGuid, ModelText Name)` (e.g. `WALL_BASE_OFFSET`, `"Base Offset"` / `"Décalage inférieur"`)
- Internal logic keys strictly on `BuiltInCategory`, `BuiltInParameter`, and shared parameter GUIDs — never display names.

### 2. Pure resolver in `BIMproxy.Core.Naming`
- `NameResolver<TKey>` indexes `(key, id, labels per language)` and resolves inputs in strict precedence order:
  1. Exact internal id (`StringComparison.Ordinal`), then case-insensitive id (`OrdinalIgnoreCase`).
  2. Normalized display label across all loaded languages (`NameNormalizer`: Unicode FormD diacritic stripping,
     `œ`/`æ` expansion, whitespace collapsing, invariant uppercase), so `"murs"`, `"WALLS"`, `"fenetres"`, and
     `"Fenêtres"` resolve identically regardless of Revit's UI language.
  3. Closest 5 suggestions ranked by Levenshtein edit distance against normalized ids and labels.
- Error mapping (`NameResolutionErrors.UnwrapOrThrow`):
  - `Ambiguous` → `ErrorCodes.AmbiguousName` (`ambiguous_name`) with sorted candidates in `details.candidates` (`DataClass.Technical`).
    Real Revit models contain genuine label collisions (e.g. `"Ceilings"` / `"Plafonds"` matches both `OST_Ceilings`
    and `OST_gbXML_Ceiling`; `"Comments"` / `"Commentaires"` matches multiple built-in parameters).
  - `NotFound` → `ErrorCodes.InvalidArguments` (`invalid_arguments`) with the 5 closest suggestions in `details.suggestions` (`DataClass.Technical`).

### 3. Cross-language label snapshots in `BIMproxy.Revit.Naming`
- Verified against Revit 2027 `RevitAPI.xml`:
  - `LabelUtils.GetLabelFor(BuiltInCategory)` (`<since>2020</since>`) has **no** `LanguageType` overload — it only returns the running Revit language.
  - `LabelUtils.GetLabelFor(BuiltInParameter, LanguageType)` (`<since>2020</since>`) only covers installed language packs.
  - `Category.BuiltInCategory` (`<since>2023</since>`) is available on every supported Revit version (2024–2027), requiring no `#if REVIT20xx`.
- A Debug-only dev IPC command (`bimproxy/dev/dumpLabels`) dumps `LabelUtils.GetLabelFor` for every valid `BuiltInCategory`
  and `BuiltInParameter` of the running Revit session to deterministic, LF-normalized UTF-8 JSON.
- Snapshots dumped from Revit 2027 (`Labels/en.json` and `Labels/fr.json`, 1,084 categories and 3,792 parameters each)
  are embedded in `BIMproxy.Revit`.
- At runtime, `CategoryCatalog` and `ParameterCatalog` initialize lazily on Revit's main thread (keeping startup light),
  combining each enum value's internal id, its live Revit session label (`current`), and the embedded `en` and `fr`
  tables. Enum values present in the Revit 2027 snapshot that do not exist in older Revit versions (2024–2026) are
  naturally ignored because iteration starts from the running Revit version's enum.

### 4. `list_categories` cost model
- Enumerates `doc.Settings.Categories`, filters out `BuiltInCategory.INVALID` and `CategoryType.Invalid`, excludes
  `internal` categories unless `kind: "internal"` or an explicit `category` filter is requested, sorts by `BuiltIn`
  id (`StringComparer.Ordinal`), and paginates via `Paginator`.
- `hasElements` is omitted unless `includeCounts: true`, in which case it runs one quick
  `FilteredElementCollector(doc).OfCategory(builtIn).WhereElementIsNotElementType().GetElementCount() > 0`
  lazily for each category on the requested page only (never for categories outside the page).

## Consequences
- Every future tool accepting a category or parameter (`query_elements`, `get_parameters`, `set_parameters`, etc.)
  reuses `CategoryCatalog` / `ParameterCatalog` and gets EN/FR/current-language resolution, ambiguity reporting, and
  typo suggestions automatically.
- Additional languages (e.g. German, Spanish) can be added later by dumping another `Labels/<lang>.json` without
  code changes.
- Embedded JSON files (~330 KB total uncompressed) add negligible assembly size and load once per Revit session.
