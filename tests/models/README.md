# Test models

Generated from the default Autodesk Revit 2027 project template by `scripts/generate-test-models.ps1`
(Debug add-in, `bimproxy/dev/generateTestModels`). They contain **no customer data**. Stored with Git LFS.
Tests always work on copies in `.work/` (ignored by Git).

| Model | Content |
|---|---|
| `BIMproxy-Test-Link.rvt` | Minimal Revit model generated from the default template, linked into `BIMproxy-Test-Levels.rvt` and `BIMproxy-Test-Building.rvt` |
| `BIMproxy-Test-Levels.rvt` | 5 levels (`BIMproxy L00` 0 m, `BIMproxy L01` 3.2 m, `BIMproxy L02` 6.4 m, `BIMproxy Roof` 9.6 m, and a prompt-injection probe level at 12.8 m) with a floor plan per level; 2 straight grids (`A` 20 m along X, `1` 15 m along Y); 3 basic walls (`W-01`..`W-03` with shared text parameter `BIMproxy Shared Tag`); 2 sheets (`A-101` "Ground floor plan" without title block, placeholder `A-900` "Details"); 1 Revit link (`BIMproxy-Test-Link.rvt`, rotated 30 deg around Z and translated by (10, 5, 2) m) |
| `BIMproxy-Test-Offset.rvt` | Same levels, floor plans, grids, 3 walls and 2 sheets as `BIMproxy-Test-Levels.rvt`; project base point moved 10 m up and shared position set to (100, 200, 5) m rotated 30 deg from True North (coordinate system tests); no Revit link |
| `BIMproxy-Test-Building.rvt` | Building model for the overview and write tests: 3 levels (`B L00` 0 m, `B L01` 3.2 m, `B Roof` 6.4 m) with a floor plan per level (28 non-template views total: 3 plans, 4 elevations, 21 schedules); 12 basic walls (on `B L00` and `B L01`: 4 exterior walls forming a 20 m x 12 m rectangle + 2 interior partitions = 6 walls/level, `B-L01-W1` Comments = `Fire rating EI 60`); 2 floors (1 per floor level); 4 doors (2/level, hosted from default template); 4 windows (2/level, hosted from default template); 6 rooms (3 closed spaces/level: `001 Lobby`, `002 Meeting Room`, `003 Archive` with Comments `jean.canari@example.com`, `101 Office 101`, `102 Room Canary Tower`, `103 Office 103`); Project Information filled with canary values (`Canary Client SA`, `Canary Tower`, `1 rue du Canari 75001 Paris`, `Jean Canari`); 1 sheet (`A-101` "Level 1 floor plan" with the `B L01` floor plan viewport placed on it); 1 Revit link (`BIMproxy-Test-Link.rvt`, rotated 30 deg around Z and translated by (10, 5, 2) m) |
| `BIMproxy-Test-MEP.rvt` | MEP model (`start-revit.ps1 -Model BIMproxy-Test-MEP.rvt`): built from the systems (or mechanical) template found next to the default template (matching its language when possible), one level `M L00` at 0 m with a floor plan; the template provides duct, pipe, cable tray and conduit types and the mechanical and piping system types; two air terminals (2.7 m) and two plumbing fixtures are placed when a level-based family of the category can be loaded from the Revit libraries. What could not be created is listed in `BIMproxy-Test-MEP.notes.txt` next to the model; the MEP integration test skips when types are missing |
| `BIMproxy-Test-Family.rfa` | Minimal Revit family generated from the default generic model family template (document-kind and active-document switch tests) |

Every floor plan of the Building model shows the latest phase (where the generated elements are built). The OCR check of the vision tools is tested by adding a level named after the project in the working copy (VisionAcceptanceInRevitTests).

Not generated yet: worksharing, known warnings, rotated project north.

The test models are test fixtures only: they are never shipped. Revit links inside them use relative paths, and the generator writes no user or machine path into them.
