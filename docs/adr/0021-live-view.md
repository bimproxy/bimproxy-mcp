# ADR 0021: Live view of the elements touched by the AI

Status: accepted

## Context
The elements read or changed by the current action are highlighted briefly in the active view, without
changing the document and without an undo entry. Clicking an action in the history highlights its elements again.

## Decision
- **DirectContext3D server** (`Autodesk.Revit.DB.DirectContext3D`, `IDirectContext3DServer`, registered through
  `ExternalServices`; available in Revit 2024-2027, check the `<since>` tags in the compatibility layer). It draws
  the edges of the bounding box of each highlighted element as a line buffer in the BIMproxy accent color
  (`docs/contributing/ui-design.md`), with a light transparent fill of the boxes. Nothing is written in the document.
- **What is highlighted**: the elements of `created` and `modified` of a write; for reads, the elements returned by
  `get_element`, `get_element_geometry` and `set_selection` only (not lists, to stay quiet). At most 200 elements;
  above, the first 200 and nothing more.
- **Duration**: 4 seconds, then the server stops drawing and refreshes the view. A new action replaces the previous
  highlight.
- **History**: clicking an entry highlights its elements again (unique ids from the journal; elements that no longer
  exist are skipped).
- **Setting**: "Show the AI's actions in the view" in the settings, on by default.
- The selection of the user is never changed.

## Rejected options
- Changing the selection (`UIDocument.Selection.SetElementIds`): takes over the user's selection.
- Graphic overrides in the view: changes the document and the undo stack.
- `TemporaryGraphicsManager`: draws in-canvas controls from images, not element outlines; kept as a possible marker
  for a single point later.
