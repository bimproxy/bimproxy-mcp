// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;

namespace BIMproxy.Revit.Commands.Vision;

/// <summary>Handler for <c>create_3d_view_with_section_box</c>.</summary>
public sealed class Create3DViewHandler : RevitToolHandler<Create3DViewRequest, CaptureResult>
{
    private const int MaxElements = 200;
    private const double DefaultMarginMetres = 1.0;
    private const double MaxMarginMetres = 50.0;

    private readonly ViewCapturer _capturer;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="capturer">Capture pipeline.</param>
    /// <param name="text">Model text factory.</param>
    public Create3DViewHandler(ToolHandlerServices services, ViewCapturer capturer, ModelTextFactory text)
        : base(services)
    {
        _capturer = capturer;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Create3DViewTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<Create3DViewRequest> RequestTypeInfo => ContractsJsonContext.Default.Create3DViewRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<CaptureResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseCaptureResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override CaptureResult Execute(ToolCall<Create3DViewRequest> toolCall)
    {
        Create3DViewRequest request = toolCall.Request;
        int width = ViewCapturer.ValidateWidth(request.Width);
        string direction = VisionGeometry.ParseDirection(request.Direction);
        Document document = toolCall.Document.Document;
        (XYZ min, XYZ max) = ResolveBox(document, request);
        BoundingBox3D box = VisionGeometry.ToProjectBox(document, min, max);

        if (!request.Permanent || request.DryRun)
        {
            var temporary = new CapturedView(null, null, ViewType.ThreeD.ToString(), null, Temporary: true);
            return _capturer.Capture(toolCall, width, doc =>
                new PreparedView(VisionViews.Create3D(doc, min, max, direction, null), temporary, direction, box));
        }

        ElementId id = VisionViews.CreatePermanent(document, toolCall.ToolName, "BIMproxy 3D", doc => VisionViews.Create3D(doc, min, max, direction, null));
        CapturedView description = CaptureViewHandler.Describe((View)document.GetElement(id), _text);
        return _capturer.Capture(toolCall, width, doc => new PreparedView((View)doc.GetElement(id), description, direction, box));
    }

    private static (XYZ Min, XYZ Max) ResolveBox(Document document, Create3DViewRequest request)
    {
        if ((request.Ids is null) == (request.Box is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give either 'ids' or 'box', not both and not neither.", "Pass element ids from query_elements, or a box in project coordinates.");
        }

        if (request.Box is { } box)
        {
            if (box.Min.Count != 3 || box.Max.Count != 3 || box.Min[0] >= box.Max[0] || box.Min[1] >= box.Max[1] || box.Min[2] >= box.Max[2])
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'box' needs 3 coordinates for min and max, with min smaller than max on every axis.", "Fix the box and retry.");
            }

            return (VisionGeometry.ProjectToInternal(document, box.Min[0], box.Min[1], box.Min[2]),
                    VisionGeometry.ProjectToInternal(document, box.Max[0], box.Max[1], box.Max[2]));
        }

        double margin = request.Margin ?? DefaultMarginMetres;
        if (margin < 0 || margin > MaxMarginMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'margin' must be between 0 and 50 metres.", "Retry with a margin in range, or omit it (default 1 m).");
        }

        IReadOnlyList<Element> elements = VisionGeometry.ResolveElements(document, request.Ids, MaxElements);
        return VisionGeometry.UnionBox(elements, VisionGeometry.Feet(margin));
    }
}
