// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;

namespace BIMproxy.Revit.Commands.Vision;

/// <summary>Handler for <c>capture_elements</c>.</summary>
public sealed class CaptureElementsHandler : RevitToolHandler<CaptureElementsRequest, CaptureResult>
{
    private const int MaxElements = 200;
    private const double MarginMetres = 0.3;

    private readonly ViewCapturer _capturer;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="capturer">Capture pipeline.</param>
    public CaptureElementsHandler(ToolHandlerServices services, ViewCapturer capturer)
        : base(services)
    {
        _capturer = capturer;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CaptureElementsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CaptureElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.CaptureElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<CaptureResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseCaptureResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override CaptureResult Execute(ToolCall<CaptureElementsRequest> toolCall)
    {
        int width = ViewCapturer.ValidateWidth(toolCall.Request.Width);
        string direction = VisionGeometry.ParseDirection(toolCall.Request.Direction);
        Document document = toolCall.Document.Document;
        IReadOnlyList<Element> elements = VisionGeometry.ResolveElements(document, toolCall.Request.Ids, MaxElements);
        (XYZ min, XYZ max) = VisionGeometry.UnionBox(elements, VisionGeometry.Feet(MarginMetres));
        List<ElementId> ids = elements.Select(e => e.Id).ToList();

        var description = new CapturedView(null, null, ViewType.ThreeD.ToString(), null, Temporary: true);
        BoundingBox3D box = VisionGeometry.ToProjectBox(document, min, max);
        return _capturer.Capture(toolCall, width, doc =>
            new PreparedView(VisionViews.Create3D(doc, min, max, direction, ids), description, direction, box));
    }
}
