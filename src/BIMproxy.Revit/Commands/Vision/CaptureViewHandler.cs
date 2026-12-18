// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;

namespace BIMproxy.Revit.Commands.Vision;

/// <summary>Handler for <c>capture_view</c>.</summary>
public sealed class CaptureViewHandler : RevitToolHandler<CaptureViewRequest, CaptureResult>
{
    private static readonly HashSet<ViewType> CapturableTypes =
    [
        ViewType.FloorPlan,
        ViewType.CeilingPlan,
        ViewType.EngineeringPlan,
        ViewType.AreaPlan,
        ViewType.Section,
        ViewType.Elevation,
        ViewType.Detail,
        ViewType.ThreeD,
        ViewType.DraftingView,
    ];

    private const int MaxElements = 200;
    private const double DefaultMarginMetres = 0.5;
    private const double MaxMarginMetres = 50;

    private readonly ViewCapturer _capturer;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CaptureViewHandler(ToolHandlerServices services, ViewCapturer capturer, ModelTextFactory text)
        : base(services)
    {
        _capturer = capturer;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CaptureViewTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CaptureViewRequest> RequestTypeInfo => ContractsJsonContext.Default.CaptureViewRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<CaptureResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseCaptureResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <summary>Describes an existing view for the AI.</summary>
    internal static CapturedView Describe(View view, ModelTextFactory text) => new(
        RevitElements.ToRef(view),
        text.Create(view.Name, DataClass.Technical),
        view.ViewType.ToString(),
        view is View3D { IsTemplate: false, IsPerspective: true } || view.get_Parameter(BuiltInParameter.VIEW_SCALE) is null || view.Scale <= 0 ? null : view.Scale,
        Temporary: false);

    /// <inheritdoc />
    protected override CaptureResult Execute(ToolCall<CaptureViewRequest> toolCall)
    {
        int width = ViewCapturer.ValidateWidth(toolCall.Request.Width);
        Document document = toolCall.Document.Document;
        View view = document.GetElement(new ElementId(toolCall.Request.ViewId)) as View
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Use an id returned by list_views.");
        if (view is ViewSheet)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "This id is a sheet.", "Use capture_sheet for sheets (views toolset).");
        }

        if (view.IsTemplate || !CapturableTypes.Contains(view.ViewType) || !view.CanBePrinted)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "This view cannot be captured as an image (template, schedule, legend or browser view).", "Choose a plan, ceiling plan, section, elevation, detail, 3D, drafting or area plan view from list_views.");
        }

        CapturedView description = Describe(view, _text);
        Framing? framing = ResolveFraming(document, view, toolCall.Request);
        return _capturer.Capture(toolCall, width, doc =>
        {
            var prepared = (View)doc.GetElement(view.Id);
            if (framing is null)
            {
                return new PreparedView(prepared, description, ExtentMetres: VisionViews.HorizontalExtentMetres(prepared));
            }

            VisionViews.Frame(prepared, framing.Min, framing.Max);
            if (framing.Requested.Count > 0 && VisionViews.NotVisibleIn(doc, prepared, framing.Requested) is { Count: > 0 } hidden)
            {
                toolCall.Warnings.Add(new ToolWarning(
                    "not_visible_in_view",
                    hidden.Count + " of the requested elements are not visible in this view (hidden, other level or outside its range) and are not in the image.",
                    ElementIds: hidden));
            }

            return new PreparedView(
                prepared,
                description,
                SectionBox: prepared is View3D ? VisionGeometry.ToProjectBox(doc, framing.Min, framing.Max) : null,
                Frame: VisionGeometry.ToProjectBox(doc, framing.Min, framing.Max),
                ExtentMetres: VisionViews.HorizontalExtentMetres(prepared));
        });
    }

    private static Framing? ResolveFraming(Document document, View view, CaptureViewRequest request)
    {
        if (request.ElementIds is null && request.Box is null)
        {
            return null;
        }

        if (request.ElementIds is not null && request.Box is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give either 'elementIds' or 'box', not both.", "Pass element ids from query_elements, or a box in project coordinates.");
        }

        if (view.ViewType == ViewType.DraftingView)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A drafting view has no model to frame.", "Capture it whole, without 'elementIds' or 'box'.");
        }

        if (request.Box is { } box)
        {
            if (box.Min.Count != 3 || box.Max.Count != 3 || box.Min[0] >= box.Max[0] || box.Min[1] >= box.Max[1] || box.Min[2] >= box.Max[2])
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'box' needs 3 coordinates for min and max, with min smaller than max on every axis.", "Fix the box and retry.");
            }

            return new Framing(
                VisionGeometry.ProjectToInternal(document, box.Min[0], box.Min[1], box.Min[2]),
                VisionGeometry.ProjectToInternal(document, box.Max[0], box.Max[1], box.Max[2]),
                []);
        }

        double margin = request.Margin ?? DefaultMarginMetres;
        if (double.IsNaN(margin) || margin < 0 || margin > MaxMarginMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'margin' must be between 0 and 50 metres.", "Retry with a margin in range, or omit it (default 0.5 m).");
        }

        IReadOnlyList<Element> elements = VisionGeometry.ResolveElements(document, request.ElementIds, MaxElements);
        (XYZ min, XYZ max) = VisionGeometry.UnionBox(elements, VisionGeometry.Feet(margin));
        return new Framing(min, max, [.. elements.Select(e => e.Id)]);
    }

    // The box to show (internal feet) and the elements asked for, whose visibility is reported.
    private sealed record Framing(XYZ Min, XYZ Max, IReadOnlyCollection<ElementId> Requested);
}
