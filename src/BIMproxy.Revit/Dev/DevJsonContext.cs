// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System.Text.Json.Serialization;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Revit.Dev;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(GenerateTestModelsParams))]
[JsonSerializable(typeof(GenerateTestModelsResult))]
[JsonSerializable(typeof(MutateLevelParams))]
[JsonSerializable(typeof(MutateLevelResult))]
[JsonSerializable(typeof(DumpLabelsParams))]
[JsonSerializable(typeof(DumpLabelsResult))]
[JsonSerializable(typeof(FamilyDocumentParams))]
[JsonSerializable(typeof(FamilyDocumentResult))]
[JsonSerializable(typeof(ListTestWallsResult))]
[JsonSerializable(typeof(RoofSketchProbeParams))]
[JsonSerializable(typeof(RoofSketchProbeResult))]
[JsonSerializable(typeof(SetProjectInfoParams))]
[JsonSerializable(typeof(SetProjectInfoResult))]
[JsonSerializable(typeof(CapturePanelParams))]
[JsonSerializable(typeof(CapturePanelResult))]
[JsonSerializable(typeof(DevOverlayParams))]
[JsonSerializable(typeof(DevOverlayResult))]
[JsonSerializable(typeof(SetAiAccessParams))]
[JsonSerializable(typeof(SetAiAccessResult))]
[JsonSerializable(typeof(UndoLastResult))]
[JsonSerializable(typeof(DevCircuitBreakerParams))]
[JsonSerializable(typeof(DevCircuitBreakerResult))]
[JsonSerializable(typeof(LiveViewParams))]
[JsonSerializable(typeof(LiveViewDevResult))]
[JsonSerializable(typeof(DevApprovalModeParams))]
[JsonSerializable(typeof(DevApprovalModeResult))]
[JsonSerializable(typeof(DevActiveDocumentParams))]
[JsonSerializable(typeof(DevActiveDocumentResult))]
[JsonSerializable(typeof(DevExpertModeParams))]
[JsonSerializable(typeof(DevExpertModeResult))]
[JsonSerializable(typeof(DevRevealParams))]
[JsonSerializable(typeof(DevFilesParams))]
[JsonSerializable(typeof(DevFilesResult))]
[JsonSerializable(typeof(DevPendingParams))]
[JsonSerializable(typeof(DevPendingResult))]
[JsonSerializable(typeof(DevCloseDocumentParams))]
[JsonSerializable(typeof(DevCloseDocumentResult))]
[JsonSerializable(typeof(DevWorksharingParams))]
[JsonSerializable(typeof(DevWorksharingResult))]
[JsonSerializable(typeof(CanaryInventoryParams))]
[JsonSerializable(typeof(CanaryInventoryResult))]
[JsonSerializable(typeof(DevRevealResult))]
[JsonSerializable(typeof(DevWriteProbeRequest))]
[JsonSerializable(typeof(ToolResponse<WriteResult<DevWriteProbeData>>))]
internal sealed partial class DevJsonContext : JsonSerializerContext;
#endif
