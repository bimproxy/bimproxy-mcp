# Test models

The Revit models of the integration tests and of the bench. They are **generated, not distributed**: the repository
holds the generators, the `*.facts.json` files (the expected numbers, written by the generators, no element id) and the
`*.canaries.json` files (the sensitive strings of each model, for the leak scan), not the `.rvt` and `.rfa` files.
The integration tests and the bench need the models: generate them first. They contain **no customer data**.

## Generate them

Revit 2027 and the Debug add-in are needed (`.\scripts\build.ps1`, then `.\scripts\deploy.ps1`).

```powershell
.\scripts\start-revit.ps1 -NoModel
.\scripts\models\generate-test-models.ps1        # Link, Levels, Offset, Building, MEP, Family
.\scripts\stop-revit.ps1
.\scripts\models\generate-test-models.ps1 -Large # Revit closed; needs the Link model
.\scripts\models\generate-modelling-model.ps1    # Revit closed; also -Rotated and -State Warnings
.\scripts\models\generate-school-model.ps1       # Revit closed; also -Rotated and -State WallsUnderRoof, ButterflyRoof, SlabOnTerrain
```

Every generator starts from the default Autodesk Revit 2027 template (or from the Link model it produced), writes no
user or machine path into the model, and is deterministic. Tests always work on copies in `.work/` (ignored by Git).

## What each model holds

| Model | Generator | Content |
|---|---|---|
| `BIMproxy-Test-Link.rvt` | `generate-test-models.ps1` | Minimal model of the default template, linked into Levels and Building. |
| `BIMproxy-Test-Levels.rvt` | `generate-test-models.ps1` | 5 levels with a floor plan each (one named as a prompt-injection probe), 2 grids, 3 walls with a shared parameter, 2 sheets, the Link model rotated 30 degrees and moved. |
| `BIMproxy-Test-Offset.rvt` | `generate-test-models.ps1` | The Levels model without link, project base point 10 m up, shared position (100, 200, 5) m rotated 30 degrees from True North. |
| `BIMproxy-Test-Building.rvt` | `generate-test-models.ps1` | 3 levels, 12 walls, 2 floors, 4 doors, 4 windows, 6 rooms, a sheet with a plan, the Link model, canary values in Project Information and comments. |
| `BIMproxy-Test-MEP.rvt` | `generate-test-models.ps1` | Systems template: ducts, pipes, trays, conduits, air terminals, fixtures, three spaces, a zone, an electrical panel and fixtures. What the template could not provide is listed in `BIMproxy-Test-MEP.notes.txt` and in the facts. |
| `BIMproxy-Test-Family.rfa` | `generate-test-models.ps1` | Minimal generic model family (document-kind tests). |
| `BIMproxy-Test-Large.rvt` | `generate-test-models.ps1 -Large` | 12 levels, 4,140 walls, 1,200 doors, 600 rooms, 432 plans on sheets: the read-chaining measurement (ADR 0030, evaluations `50-` to `56-`). |
| `BIMproxy-Test-Plateau.rvt` | `generate-modelling-model.ps1` | Office floor of the modelling evaluations: 3 levels, uneven grids A-F and 1-5, facade and core, partitions with prepared traps on level 1. |
| `BIMproxy-Test-Plateau-Rotated.rvt` | `generate-modelling-model.ps1 -Rotated` | The plateau with every coordinate rotated 17.3 degrees, so no wall or grid is parallel to an axis. |
| `BIMproxy-Test-Plateau-Rotated-Warnings.rvt` | `generate-modelling-model.ps1 -State Warnings` | The rotated plateau with three defects Revit reports as warnings (overlapping walls, duplicate columns). |
| `BIMproxy-Test-School.rvt` | `generate-school-model.ps1` | An existing school wing on sloped terrain and the types of its extension. |
| `BIMproxy-Test-School-Rotated.rvt` | `generate-school-model.ps1 -Rotated` | The school rotated 17.3 degrees, other canary values. |
| `BIMproxy-Test-School-*.rvt` (WallsUnderRoof, ButterflyRoof, SlabOnTerrain) | `generate-school-model.ps1 -State <name>` | Prepared starting states of single school evaluations. |

The exact content of each model (names, types, coordinates, prepared situations) is in its generator, and the expected
numbers in its facts file. Every floor plan of the Building model shows the latest phase, where the generated elements
are built.

The worksharing fixture is built outside the repository by `scripts/models/generate-workshared-model.ps1`.
