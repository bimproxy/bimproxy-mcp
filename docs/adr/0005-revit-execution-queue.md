# ADR 0005: Revit execution queue

Status: accepted (2026-11-26). Security-sensitive.

## Decision
`RevitExecutor` (`IRevitExecutor`) is the only way to touch the Revit API: one `ExternalEvent` created in `OnStartup`,
one FIFO queue, work items executed on the main thread inside `Execute(UIApplication)`.
- Each work item is Pending, then Running or Abandoned (atomic transition). An abandoned item never runs.
- **Queue wait timeout** (15 s): if Revit does not pick the item up (modal dialog, running command, edit mode),
  it is abandoned with `revit_busy` and a hint for the AI. Never a blocking wait without timeout.
- Cancellation before start abandons the item (`cancelled`); after start it is cooperative (token checked by handlers).
- Time slicing: at most 250 ms of work per callback, then re-raise, so Revit stays responsive.
- `ExternalEvent.Raise()` results other than Accepted/Pending fail the item immediately.
- Exceptions of a work item are transferred to the awaiting caller, which maps them (ADR 0006).

## Consequences
- A long operation must be split in batches by its handler to report progress and honour cancellation.
- Incompatible Revit states are detected explicitly before handlers run or when the queue waits, instead of surfacing
  only as generic `revit_busy` or Revit API exceptions.

## States
Incompatible Revit states are handled in two layers, with pure decision rules in `BIMproxy.Core.Execution.RevitStatePolicy`:

1. **Event-driven state monitor (`RevitStateMonitor`, subscribed in `OnStartup`, unsubscribed in `OnShutdown`)**:
   - **Modal dialogs**: `UIControlledApplication.DialogBoxShowing` (`<since>2010</since>`, reading only technical `DialogId`, `<since>2017</since>`, with technical fallback `MessageBox`/`TaskDialog`/`UnknownDialog`, never reading `Message` and never calling `OverrideResult`) and `UIControlledApplication.DisplayingOptionsDialog` (`<since>2013</since>`, recorded as `Dialog_Revit_Options`). Cleared on `UIControlledApplication.Idling` (`<since>2010</since>`, O(1) volatile check, never calling `SetRaiseWithoutDelay`) and when `RevitExecutor.Execute` runs.
   - **Worksharing synchronization**: `ControlledApplication.DocumentSynchronizingWithCentral` / `DocumentSynchronizedWithCentral` (`<since>2010</since>`) and `DocumentReloadingLatest` / `DocumentReloadedLatest` (`<since>2021</since>`), reference-counted per document id and cleared defensively on `DocumentClosing` (`<since>2012</since>`).
   - **Queue wait feedback & timeout mapping**: if a queued work item stays `Pending` for more than 1 s, `RevitExecutor` publishes `ActivityState.WaitingForRevit` with the known technical cause (dialog id, `"Document synchronizing with central"`, or `"Revit is busy"`), displayed by `PanelViewModel` as `"Waiting for Revit: <cause>"`. If the 15 s queue timeout expires, `RevitStatePolicy` maps an open dialog to `revit_dialog_open` (hint: `"A Revit dialog is open (<dialog id>). Ask the user to close it, then retry."`), an active sync to `document_synchronizing`, and any other blocking state (running interactive command, edit mode blocking `ExternalEvent`) to `revit_busy`.

2. **Pre-handler document guard (`RevitStateGuard`, called in `RevitToolHandler` right after document resolution)**:
   - **Synchronizing document**: refused with `document_synchronizing`.
   - **Document kind**: compared against `ToolDescriptor.DocumentKinds` (`Project` by default, flags `Project`/`Family`); mismatch refused with `wrong_document_kind`.
   - **Edit mode**: checked via `Compatibility.RevitDocumentState.GetActiveEditModeName` using `Document.GetActiveEditMode()` / `EditModeType` (`<since>2026</since>`) on Revit 2026+, refusing with `revit_edit_mode` and the `EditModeType` name. (`Document.IsInEditMode()` appeared in point release 2025.2 and is not called unconditionally on 2025.0/2025.1; Revit 2024–2025 rely on the queue wait timeout when an edit mode blocks `ExternalEvent`.)
   - **Read-only document**: `Document.IsReadOnly` refuses non-`Read` tools (`View`, `Write`, `Destructive`, `Script`) with `document_read_only`; `Read` tools pass.

3. **States without a reliable Revit query API**:
   - No Revit API exposes an arbitrary running interactive command (e.g. a placement command waiting for a user click). These states never use polling on Revit's main thread and fall back cleanly to the 1 s `WaitingForRevit` notification and 15 s `revit_busy` queue timeout.
