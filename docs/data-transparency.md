# Data that can be sent to the AI

Exhaustive list, maintained with every tool. BIMproxy sends data **only** in responses to the local MCP client;
what the client does with it (for example, sending it to an AI provider) is decided by the client.

**Anonymization is on by default** (level `protected`, docs/adr/0016-anonymization.md). Every value read from the
model has a data class; identity, person, location and file values are replaced by stable aliases such as
`PROJECT_1`, `PERSON_3` or `FILE_1`, and every known sensitive value is replaced wherever it appears. The active level
is in the `privacy` field of every response.

Known sensitive values are, from the first call on a document: every Project Information value (client, project
name and number, address and each of its lines, building, author, organization, issue date, status, and all other text
parameters of Project Information), the Revit user name, the Windows user name, the machine name and the user profile
path. Aliases are stable per project (copies of a model share them) and stored encrypted for the Windows user in
`%LOCALAPPDATA%\BIMproxy\privacy\` (never sent). The level is Protected; only `%LOCALAPPDATA%\BIMproxy\settings.json` can change it, for an exceptional project (no control in the window). History › "What the AI sees" shows, on this computer only, each alias next to its real value; masked values are never kept, so they cannot be shown. Aliases written by the AI in `query_elements` text criteria are compared with the real values; the answer still carries the aliases.

| Tool | Data sent | From the model file | Data class | What the AI sees by default |
|---|---|---|---|---|
| every tool | opaque document id (hash), document title, model version token, units, privacy level | document title | FilePath | `FILE_n` alias |
| `list_revit_instances` | for each reachable Revit session: process id (PID), Revit version, connected flag | none | — | PID, Revit version, connected flag (no user, machine or document names) |
| `list_documents` | for each open document: opaque document id, title (never path), kind (`project`/`family`), active/workshared/read-only/modified/linked flags | document titles | FilePath | `FILE_n` alias |
| `get_document_info` | document kind, Revit version last saved in, workshared/detached/read-only/modified flags, project length unit (Forge id and symbol), coordinates summary for projects (project base point and survey point relative to internal origin in m, angle to true north in degrees, shared coordinates acquired flag); no Project Information or geolocation | none (besides envelope `document.title`) | — | technical flags, units, relative coordinates |
| `get_model_overview` | compact document overview: document kind, saved Revit version, worksharing/modified flags, project length unit; for projects: coordinates summary (base points relative to internal origin in m, true north angle in degrees, shared coordinates flag), up to 30 levels (id, unique id, name, project elevation in m, span), up to 20 phase names in sequence order, worksharing status and open/closed user workset counts, Revit (loaded/not loaded) and CAD link counts, non-zero instance counts for 18 main categories (built-in id and display name), non-template view counts by kind, sheet count, and rules presence flag | level names, phase names, category display names (besides envelope `document.title`) | Technical | clear, known sensitive values aliased (`document.title` as `FILE_n`) |
| `list_levels` | for each level: element id, unique id, name, elevation (m, project base point), building story flag | level names | Technical | clear, known sensitive values aliased |
| `list_grids` | for each grid: element id, unique id, name, curved flag, curve length (m) | grid names | Technical | clear, known sensitive values aliased |
| `list_phases` | for each phase: element id, unique id, name, 1-based sequence | phase names | Technical | clear, known sensitive values aliased |
| `list_worksets` | for each user workset: workset id, unique id (GUID), name, open/editable/default flags, owner | workset names; owner user names | Technical; Person | names clear (known sensitive values aliased); owners as `PERSON_n` alias |
| `list_views` | for each view: element id, unique id, name, view type, template flag, generating level reference, scale | view names | Technical | clear, known sensitive values aliased |
| `list_sheets` | for each sheet: element id, unique id, sheet number, sheet name, placeholder flag, placed view count | sheet numbers and names | Technical | clear, known sensitive values aliased |
| `get_changes_since` | added and modified element refs (id, unique id), deleted element ids, transaction names, from/to model version tokens | transaction names | Technical | clear, known sensitive values aliased |
| `list_families` | for each family with types: name, category (built-in id and display name), loadable flag, Family element ref (loadable only), type count | family names, category display names | Technical | clear, known sensitive values aliased |
| `list_types` | for each element type: element ref, name, family name, category | type and family names, category display names | Technical | clear, known sensitive values aliased |
| `capture_view`, `capture_elements`, `capture_sheet`, `create_section`, `create_3d_view_with_section_box` | a JSON description (view type, scale, direction, section box in m, image size, masked items, OCR result, up to 20 visible categories with counts, view name for an existing view) **and an image** (PNG, or JPEG above 1.5 MB, 256 to 2048 px wide) | the drawing of the view; view and category names | Technical (names); image | before export, annotations, text, tags, title blocks, raster images, imported CAD and model text are hidden; levels and grids stay visible; a local offline OCR (`ocr\BIMproxy.Ocr.exe`) reads the image and every line holding a known sensitive value or personal data is covered by an opaque box; the capture is refused if the OCR is unavailable. Open level: no masking, no OCR. Strict: same as Protected, `capture_sheet` refused. The exact image is in History › "What the AI sees" (docs/adr/0019-vision.md) |
| `list_categories` | for each category: built-in id, display name, kind (`model`/`annotation`/`analytical`/`internal`), optional `hasElements` flag | category display names | Technical | clear, known sensitive values aliased |
| `list_links` | for each Revit link: instance and type refs, file name (never path), load state, nested flag, placement transform (origin in m relative to project base point, basisX/Y/Z), shared positioning flag when available; for each CAD link/import: instance ref, file name (never path), linked flag, view-specific flag, optional owner view ref | link file names | FilePath | `FILE_n` alias |
| `get_element` | for each element: element ref (id, unique id), category ref, name, type ref, type name, level ref, element-type flag; not-found ids | category names, element names, type names | Technical | clear, known sensitive values aliased |
| `get_element_geometry` | requested coordinate frame (`project`/`internal`/`shared`), units (metres, degrees, north reference), and for each element: element ref, axis-aligned bounding box, optional location (point/rotation or curve), optional simplified coarse curves (lines, arcs, polylines up to 32 points; never meshes/faces), or `geometry: null` with reason; not-found ids | none (numeric geometry and ids only) | — | numeric geometry in declared frame, element ids and unique ids |
| `get_parameters` | for each parameter: parameter ref (built-in id / shared GUID / name), storage type, typed value (text, integer, double with Forge unit id, or element ref), formatted display value, read-only/shared/instance flags | parameter text values; parameter names and formatted display values | FreeText; Technical | text values: known sensitive values aliased (masked in Strict); names and display values: clear, known sensitive values aliased |
| `query_elements` | for each matching element (selected fields only): element ref (id, unique id), optional name, category ref, type summary (ref, type name, family name), level ref, element-type flag, 3D bounding box and location (project coordinates, m), and requested typed parameters | parameter text values; element, category, type, family, parameter names and formatted display values | FreeText; Technical | text parameter values: known sensitive values aliased (masked in Strict); names and display values: clear, known sensitive values aliased |
| `get_selection` | current selection of the active UI document: element refs (id, unique id) and total count | none (ids only) | — | element ids and unique ids |
| `set_selection` | new selection count after applying the requested ids in the active UI document | none | — | integer count |
| write tools (`delete_elements`, `undo_action`, the other write tools) | `WriteResult`: one-line technical summary, dry-run flag, created / modified element refs, deleted element ids, before/after values of changed fields (at most 200), undo availability and call id, replayed flag, effective risk | changed parameter values (before/after) | FreeText (values typed by data class when known) | before/after values filtered like `get_parameters`; known sensitive values aliased |
| confirmations (`confirmation_required`, elicitation prompt) | technical summary (what, how many created / modified / deleted, reversible or not, reason) | none | Technical | clear counts and summary, filtered |
| errors | error code, BIMproxy message, hint, correlation id; optional details | details values | per detail | rendered by class |

Never sent: file paths (the document id is a hash), user and machine names, the session token, geolocation.

## Kept on this computer only (never sent)
- **Aliases written by the AI are turned back into real values** before they reach Revit (`[ModelTextInput]` fields);
  the audit journal keeps the request as the AI sent it (aliases).
- **Undo records** (`%LOCALAPPDATA%\BIMproxy\audit\audit.db`, table `undo_records`): ids of created elements and the previous
  real values of changed fields, so an action can be undone later. Same retention as the journal.
- **Idempotency results** (table `idempotency`, 24 h): the response already sent to the AI (aliases), keyed by a hash
  of the request as the AI sent it.

## Limits
- Geometry stays visible: shape and organization of the building.
- BIMproxy does not control what the user writes to the AI.
- Automatic detection of free text is never perfect; the Strict level and dictionaries reduce the risk.
- For very sensitive projects, use a local AI.
