# ADR 0019: vision (images of the model sent to the AI)

Status: accepted (2026-11-27).

## Context
The AI must see the model (plans, sections, 3D, sheets) without any sensitive text leaking in the pixels, without
changing the user's views, and without leaving objects behind.

## Decisions

### 1. Every capture runs in a rolled-back transaction group
A capture opens a `TransactionGroup` named `BIMproxy: <tool> #<call id>`. Inside it, committed transactions prepare
the view (temporary view creation, view template detached, categories hidden, orientation, section box), then
`Document.ExportImage` writes the image, then the group is **rolled back**. Consequences:
- the user's views are never changed, even when the capture is made on an existing view;
- no temporary view survives the call, nothing to clean up later, no undo entry, document not marked modified;
- a crash during a capture loses only uncommitted changes (nothing is ever saved by BIMproxy).
Temporary views are still named `BIMproxy_tmp_<call id>` so that they are recognisable if anything goes wrong.
A permanent view (`create_section` with `permanent: true`, `create_3d_view_with_section_box` with `permanent: true`)
is created in a first group that is assimilated (one undo entry), then captured by the same rolled-back path.

### 2. Masking before export (first barrier)
On the captured view: view template detached, annotation categories hidden (`AreAnnotationCategoriesHidden`),
import categories hidden (`AreImportCategoriesHidden`), raster images and title blocks hidden, model text elements
hidden. On a sheet, title blocks and annotations of the sheet are hidden and every placed view is masked the same
way; viewports stay visible. The response lists what was masked (`masked`).

### 3. Local OCR check (second barrier)
After export, the image is read by `BIMproxy.Ocr.exe`, a small helper deployed next to the add-in
(`net10.0-windows10.0.19041.0`, `Windows.Media.Ocr`, offline, no network, no model data as input other than the image
file). It returns the recognised lines with their boxes. The add-in, never the helper, compares them with the
project's known sensitive values (alias table) and the personal-data detectors (e-mail, phone...). Every matching
line is covered by an opaque box (stronger than a blur). The response says `ocr: "passed" | "redacted" | "skipped"`
and how many areas were covered.
A separate process keeps the Windows Runtime out of Revit's process and works the same for Revit 2024 (.NET
Framework) and 2025+ (.NET 8/10). Fail-closed: if the helper or the OCR engine is unavailable, the capture is refused
(`capture_blocked`) in Protected and Strict levels.

### 4. Image budget
PNG by default, width 1024 px (256 to 2048), height from the view aspect ratio. Above 1.5 MB the image is re-encoded
as JPEG (quality 85). The image is returned as an MCP image block after a text block (the usual JSON envelope) that
describes the view: kind, scale, direction, size, masked categories, OCR result, visible categories with counts.

### 5. Levels
Protected (default): all of the above. Strict: same, and `capture_sheet` is refused (a sheet is mostly text).
Open: masking and OCR are skipped.

### 6. Toolsets and risk
All five vision tools are in `core`. `capture_view`, `capture_elements` and `capture_sheet` have risk `View`.
`create_section` and `create_3d_view_with_section_box` have risk `Write` because they can create a permanent view;
temporary is the default.

Amendment (2026-11-27, acceptance test): `capture_sheet`, `create_section` and `create_3d_view_with_section_box` were first
placed in `views`. Claude Desktop and Claude Code both ignore `notifications/tools/list_changed` within a
conversation: after `enable_toolset`, the new tools never became callable and the AI fell back to `capture_elements`.
A tool that the AI needs for a common request is therefore in `core`; optional toolsets are kept for large, rarely used
families of tools, and their descriptions must not be relied on for everyday requests.

### 7. History
The audit journal already stores the exact MCP content, images included (base64). The History detail shows the
image in "What the AI sees". Retention follows the journal.

## Rejected options
- Duplicating the view then deleting it: marks the document modified, leaves a view behind after a crash.
- OCR inside Revit's process: Windows Runtime projections differ between .NET Framework and .NET 8+, and add a large
  dependency to Revit's process.
- OCR in the MCP server: the server would have to receive the real sensitive values (ADR 0016: it never handles model
  text).

## Limits
- Masking cannot remove text drawn inside imported images or CAD that is not an import instance (for example text
  baked in a family's geometry); the OCR check is the safety net, and OCR is not perfect (unusual fonts, rotated or
  tiny text).
- In a workshared model, preparing an existing view needs that view to be editable; when another user owns it the
  capture fails with a clear error.

Note (2026-12-01): `enable_toolset` no longer exists; optional tools, including `capture_sheet`, are reached
through the gateway only (ADR 0022 amendment "tool list diet").
