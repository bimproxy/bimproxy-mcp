# Scripts

Development scripts, run from the repository root in PowerShell. Users install with `packaging/`, not with these.

| Script | What it does |
|---|---|
| `build.ps1` | Builds the solution (Debug, Revit 2027; `-Revit all`, `-Configuration Release`). |
| `test.ps1` | Unit tests; `-Integration` adds the tests inside Revit 2027. |
| `test-integration.ps1` | The Revit integration tests on several Revit instances at once. |
| `deploy.ps1` | Copies the Debug add-in into the Revit 2027 add-ins folder. |
| `start-revit.ps1`, `stop-revit.ps1` | Start Revit on a copy of a test model; close it only when that is safe. |
| `restart-server.ps1` | Rebuilds the MCP server used by local MCP clients. |
| `generate-docs.ps1` | Regenerates `docs/reference/tools/` and `docs/reference/data-by-tool.md`. |
| `eval.ps1`, `bench.ps1` | The AI evaluations of `evals/` and the performance benchmarks. |
| `package.ps1`, `release-signing.ps1` | The release package (zip, setup, checksums) and its signing steps. |
| `models/` | The generators of the test models (`tests/models/README.md`). |

`common.ps1` holds the helpers the other scripts share.
