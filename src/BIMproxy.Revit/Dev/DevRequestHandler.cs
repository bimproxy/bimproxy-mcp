// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core.Access;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Content;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Expert;
using BIMproxy.Revit.Hosting;
using BIMproxy.Revit.LiveView;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.UI;
using BIMproxy.Revit.UI.Overlay;
using BIMproxy.Revit.Verification;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Development-only IPC methods, compiled in Debug builds only (never shipped): routes each method to its feature.</summary>
internal sealed class DevRequestHandler : IDevRequestHandler
{
    public const string GenerateTestModelsMethod = IpcProtocol.DevMethodPrefix + "generateTestModels";
    public const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    public const string DumpLabelsMethod = IpcProtocol.DevMethodPrefix + "dumpLabels";
    public const string FamilyDocumentMethod = IpcProtocol.DevMethodPrefix + "familyDocument";

    public const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    public const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";

    public const string CapturePanelMethod = IpcProtocol.DevMethodPrefix + "capturePanel";

    public const string SetAiAccessMethod = IpcProtocol.DevMethodPrefix + "setAiAccess";

    public const string OverlayMethod = IpcProtocol.DevMethodPrefix + "overlay";

    public const string UndoLastMethod = IpcProtocol.DevMethodPrefix + "undoLast";

    public const string CircuitBreakerMethod = IpcProtocol.DevMethodPrefix + "circuitBreaker";
    public const string LiveViewMethod = IpcProtocol.DevMethodPrefix + "liveView";
    public const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";
    public const string ExpertModeMethod = IpcProtocol.DevMethodPrefix + "expertMode";
    public const string ActiveDocumentMethod = IpcProtocol.DevMethodPrefix + "activeDocument";
    public const string RevealMethod = IpcProtocol.DevMethodPrefix + "reveal";
    public const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";
    public const string CloseDocumentMethod = IpcProtocol.DevMethodPrefix + "closeDocument";
    public const string CanaryInventoryMethod = IpcProtocol.DevMethodPrefix + "canaryInventory";
    public const string PendingMethod = IpcProtocol.DevMethodPrefix + "pending";
    public const string ResetWriteWindowMethod = IpcProtocol.DevMethodPrefix + "resetWriteWindow";

    /// <summary>Asks Revit whether the sketch of a footprint roof can be edited, and tries to move its curves directly (rolled back).</summary>
    public const string RoofSketchProbeMethod = IpcProtocol.DevMethodPrefix + "roofSketchProbe";

    /// <summary>Task reports: <c>list</c>, <c>panel</c>, <c>click</c> (ADR 0037 section 5).</summary>
    public const string ReportsMethod = IpcProtocol.DevMethodPrefix + "reports";

    /// <summary>Worksharing fixture: <c>info</c>, <c>enableCentral</c>, <c>createLocal</c>, <c>openLocal</c>.</summary>
    public const string WorksharingMethod = IpcProtocol.DevMethodPrefix + "worksharing";

    /// <summary>Verification probes (ADR 0031): <c>probe</c> and <c>observeGroup</c>.</summary>
    public const string VerificationMethod = IpcProtocol.DevMethodPrefix + "verification";

    private readonly IRevitExecutor _queue;
    private readonly WriteSafetyState _safety;
    private readonly ModelTextFactory _text;
    private readonly ReportsDevMethod _reports;
    private readonly DevPanelMethods _panel;
    private readonly DevSettingsMethods _settings;
    private readonly RevealDevMethod _reveal;
    private readonly DevDocumentMethods _documents;
    private readonly DevWriteStateMethods _writeState;
    private readonly CanaryInventoryDevMethod _canaryInventory;

    public DevRequestHandler(
        IRevitExecutor queue,
        IAiAccessGate accessGate,
        PanelViewModel panelViewModel,
        Dispatcher uiDispatcher,
        LiveViewController liveView,
        BimproxySettingsStore settingsStore,
        ApprovalStateMachine approvals,
        IRevealController revealController,
        IAuditJournal journal,
        ActiveProjectTracker activeProject,
        WriteSafetyState safety,
        OverlayController overlay,
        DialogAnswerService dialogs,
        ModelTextFactory text,
        BIMproxy.Core.Writes.PendingChanges pending,
        IEgressFilterFactory egressFactory,
        ReportsDevMethod reports)
    {
        _queue = queue;
        _safety = safety;
        _text = text;
        _reports = reports;
        _panel = new DevPanelMethods(panelViewModel, uiDispatcher, overlay, liveView, settingsStore, queue);
        _settings = new DevSettingsMethods(settingsStore, panelViewModel, approvals, dialogs, accessGate);
        _reveal = new RevealDevMethod(revealController, journal, activeProject);
        _documents = new DevDocumentMethods(settingsStore);
        _writeState = new DevWriteStateMethods(queue, pending, safety);
        _canaryInventory = new CanaryInventoryDevMethod(settingsStore, egressFactory);
    }

    public async Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        if (parameters is not { } value)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Missing parameters.");
        }

        switch (method)
        {
            case GenerateTestModelsMethod:
                {
                    GenerateTestModelsParams request = Required(value, DevJsonContext.Default.GenerateTestModelsParams);
                    if (!Path.IsPathRooted(request.OutputDirectory) || !Directory.Exists(request.OutputDirectory))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "outputDirectory must be an existing absolute folder.");
                    }

                    GenerateTestModelsResult result = await OnRevitAsync(app => TestModelGenerator.Generate(app.Application, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.GenerateTestModelsResult);
                }

            case MutateLevelMethod:
                {
                    MutateLevelParams request = Required(value, DevJsonContext.Default.MutateLevelParams);
                    MutateLevelResult result = await OnRevitAsync(app => LevelMutation.Mutate(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.MutateLevelResult);
                }

            case DumpLabelsMethod:
                {
                    DumpLabelsParams request = Required(value, DevJsonContext.Default.DumpLabelsParams);
                    if (string.IsNullOrWhiteSpace(request.OutputPath) || !Path.IsPathRooted(request.OutputPath))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "outputPath must be an absolute file path.");
                    }

                    DumpLabelsResult result = await OnRevitAsync(app => LabelDumper.Dump(app.Application, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.DumpLabelsResult);
                }

            case FamilyDocumentMethod:
                {
                    FamilyDocumentParams request = Required(value, DevJsonContext.Default.FamilyDocumentParams);
                    FamilyDocumentResult result = await OnRevitAsync(app => FamilyTestModel.Handle(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.FamilyDocumentResult);
                }

            case RoofSketchProbeMethod:
                {
                    RoofSketchProbeParams request = Required(value, DevJsonContext.Default.RoofSketchProbeParams);
                    RoofSketchProbeResult result = await OnRevitAsync(app => RoofSketchProbe.Run(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.RoofSketchProbeResult);
                }

            case ListTestWallsMethod:
                {
                    ListTestWallsResult result = await OnRevitAsync(TestModelGenerator.ListTestWalls, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.ListTestWallsResult);
                }

            case SetProjectInfoMethod:
                {
                    SetProjectInfoParams request = Required(value, DevJsonContext.Default.SetProjectInfoParams);
                    SetProjectInfoResult result = await OnRevitAsync(app => ProjectInfoFixture.Set(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.SetProjectInfoResult);
                }

            case CapturePanelMethod:
                {
                    CapturePanelParams request = Required(value, DevJsonContext.Default.CapturePanelParams);
                    return JsonSerializer.SerializeToElement(_panel.HandleCapturePanel(request), DevJsonContext.Default.CapturePanelResult);
                }

            case OverlayMethod:
                {
                    DevOverlayParams request = Required(value, DevJsonContext.Default.DevOverlayParams);
                    return JsonSerializer.SerializeToElement(_panel.HandleOverlay(request), DevJsonContext.Default.DevOverlayResult);
                }

            case SetAiAccessMethod:
                {
                    SetAiAccessParams request = Required(value, DevJsonContext.Default.SetAiAccessParams);
                    return JsonSerializer.SerializeToElement(_settings.SetAiAccess(request), DevJsonContext.Default.SetAiAccessResult);
                }

            case UndoLastMethod:
                {
                    UndoLastResult result = await _writeState.UndoLastAsync(cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.UndoLastResult);
                }

            case CircuitBreakerMethod:
                {
                    DevCircuitBreakerParams request = Required(value, DevJsonContext.Default.DevCircuitBreakerParams);
                    DevCircuitBreakerResult result = await _panel.HandleCircuitBreakerAsync(request, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.DevCircuitBreakerResult);
                }

            case LiveViewMethod:
                {
                    LiveViewParams request = value.Deserialize(DevJsonContext.Default.LiveViewParams)
                        ?? new LiveViewParams("status", null, null);
                    LiveViewDevResult result = await _panel.HandleLiveViewAsync(request, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.LiveViewDevResult);
                }

            case ApprovalModeMethod:
                {
                    DevApprovalModeParams request = value.Deserialize(DevJsonContext.Default.DevApprovalModeParams)
                        ?? new DevApprovalModeParams("status");
                    DevApprovalModeResult result = await _settings.HandleApprovalModeAsync(request, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.DevApprovalModeResult);
                }

            case ActiveDocumentMethod:
                {
                    DevActiveDocumentParams request = value.Deserialize(DevJsonContext.Default.DevActiveDocumentParams) ?? new DevActiveDocumentParams();
                    DevActiveDocumentResult result = await OnRevitAsync(app => DevDocumentMethods.HandleActiveDocument(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.DevActiveDocumentResult);
                }

            case ExpertModeMethod:
                {
                    DevExpertModeParams request = value.Deserialize(DevJsonContext.Default.DevExpertModeParams) ?? new DevExpertModeParams();
                    return JsonSerializer.SerializeToElement(_settings.HandleExpertMode(request), DevJsonContext.Default.DevExpertModeResult);
                }

            case RevealMethod:
                {
                    DevRevealParams request = value.Deserialize(DevJsonContext.Default.DevRevealParams)
                        ?? new DevRevealParams("status");
                    return JsonSerializer.SerializeToElement(_reveal.HandleReveal(request), DevJsonContext.Default.DevRevealResult);
                }

            case FilesMethod:
                {
                    DevFilesParams request = value.Deserialize(DevJsonContext.Default.DevFilesParams) ?? new DevFilesParams();
                    return JsonSerializer.SerializeToElement(_settings.HandleFiles(request), DevJsonContext.Default.DevFilesResult);
                }

            case CanaryInventoryMethod:
                {
                    CanaryInventoryParams request = Required(value, DevJsonContext.Default.CanaryInventoryParams);
                    CanaryInventoryResult result = await OnRevitAsync(app => _canaryInventory.Handle(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.CanaryInventoryResult);
                }

            case CloseDocumentMethod:
                {
                    DevCloseDocumentParams request = value.Deserialize(DevJsonContext.Default.DevCloseDocumentParams) ?? new DevCloseDocumentParams();
                    DevCloseDocumentResult result = await OnRevitAsync(app => _documents.HandleCloseDocument(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.DevCloseDocumentResult);
                }

            case WorksharingMethod:
                {
                    DevWorksharingParams request = value.Deserialize(DevJsonContext.Default.DevWorksharingParams) ?? new DevWorksharingParams();
                    DevWorksharingResult result = await OnRevitAsync(app => WorksharingFixture.Handle(app, request), cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(result, DevJsonContext.Default.DevWorksharingResult);
                }

            case PendingMethod:
                {
                    DevPendingParams request = value.Deserialize(DevJsonContext.Default.DevPendingParams) ?? new DevPendingParams();
                    return JsonSerializer.SerializeToElement(_writeState.HandlePending(request), DevJsonContext.Default.DevPendingResult);
                }

            case ResetWriteWindowMethod:
                return JsonSerializer.SerializeToElement(_writeState.ResetWriteWindow(), DevJsonContext.Default.DevCloseDocumentResult);

            case VerificationMethod:
                return await OnRevitAsync(app => VerificationDevHook.Handle(app, value, _text, _safety.LastWrite.Current), cancellationToken).ConfigureAwait(false);

            case SketchTestModel.Method:
                return await OnRevitAsync(app => SketchTestModel.Handle(app, value), cancellationToken).ConfigureAwait(false);

            case ReportsMethod:
                return await _reports.HandleAsync(value, cancellationToken).ConfigureAwait(false);

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.MethodNotFound, "Unknown development method.");
        }
    }

    private static T Required<T>(JsonElement value, JsonTypeInfo<T> typeInfo)
        where T : class =>
        value.Deserialize(typeInfo) ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Missing parameters.");

    private Task<T> OnRevitAsync<T>(Func<UIApplication, T> work, CancellationToken cancellationToken) =>
        _queue.InvokeAsync((app, _) => work(app), cancellationToken);
}
#endif
