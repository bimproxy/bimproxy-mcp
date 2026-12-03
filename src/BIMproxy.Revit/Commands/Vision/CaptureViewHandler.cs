// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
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

    private readonly ViewCapturer _capturer;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="capturer">Capture pipeline.</param>
    /// <param name="text">Model text factory.</param>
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
    /// <param name="view">The view.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The description.</returns>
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
        return _capturer.Capture(toolCall, width, doc => new PreparedView((View)doc.GetElement(view.Id), description));
    }
}
