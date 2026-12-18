# Testing

```powershell
.\scripts\test.ps1               # unit and protocol tests, no Revit needed
.\scripts\test.ps1 -Integration  # integration tests, inside Revit 2027
```

## Test models

The integration tests run inside Revit 2027 on copies of the models in `tests/models`, named `BIMproxy-Test-*`. The models
are not distributed: generate them from the default Autodesk project template as described in
[`tests/models/README.md`](../../tests/models/README.md) (Revit 2027 with the deployed Debug add-in). They contain no
customer data. A pull request that does not touch Revit code does not need Revit.

## Several Revit instances

```powershell
.\scripts\test-integration.ps1                                    # whole suite, Building model, 6 instances
.\scripts\test-integration.ps1 -Instances 2 -Filter 'LeakInventory*', 'Walls*'
```

The script builds and deploys once and starts the instances one after the other. Each instance has its own working copy,
fresh data folder (`BIMPROXY_DATA_DIR`) and output folder (`BIMPROXY_TEST_OUTPUT`). It splits the tests by the durations in
`tests/BIMproxy.Revit.IntegrationTests/integration-timings.json` (updated by each run: commit it) and prints one summary.

- Six instances run the suite in about 7 minutes. More do not help while the longest test takes 6.5 minutes.
- It closes only the instances it started.
- Tests that need another model than `-Model` skip.
- To point a manual `dotnet test` run at one Revit, set `BIMPROXY_REVIT_PID` to its process id.
