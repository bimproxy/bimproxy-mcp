// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;

namespace BIMproxy.Revit.Commands.Vision;

/// <summary>Handler for <c>capture_sheet</c>.</summary>
public sealed class CaptureSheetHandler : RevitToolHandler<CaptureSheetRequest, CaptureResult>
{
    private readonly ViewCapturer _capturer;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="capturer">Capture pipeline.</param>
    /// <param name="text">Model text factory.</param>
    public CaptureSheetHandler(ToolHandlerServices services, ViewCapturer capturer, ModelTextFactory text)
        : base(services)
    {
        _capturer = capturer;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CaptureSheetTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CaptureSheetRequest> RequestTypeInfo => ContractsJsonContext.Default.CaptureSheetRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<CaptureResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseCaptureResult;

    /// <inheritdoc />
    protected override CaptureResult Execute(ToolCall<CaptureSheetRequest> toolCall)
    {
        if (toolCall.Egress.Level == PrivacyLevel.Strict)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Sheets are not captured in the Strict privacy level.", "Capture the views placed on the sheet with capture_view instead.");
        }

        int width = ViewCapturer.ValidateWidth(toolCall.Request.Width);
        Document document = toolCall.Document.Document;
        ViewSheet sheet = document.GetElement(new ElementId(toolCall.Request.SheetId)) as ViewSheet
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'sheetId' is not a sheet of this document.", "Use an id returned by list_sheets.");
        if (sheet.IsPlaceholder)
        {
            throw new BimproxyException(ErrorCodes.ViewNotCapturable, "This sheet is a placeholder and has nothing to show.", "Choose another sheet from list_sheets.");
        }

        CapturedView description = CaptureViewHandler.Describe(sheet, _text) with { Scale = null };
        return _capturer.Capture(toolCall, width, doc =>
        {
            List<View> placed = sheet.GetAllPlacedViews().Select(id => doc.GetElement(id)).OfType<View>().ToList();
            return new PreparedView(sheet, description, AlsoMask: placed);
        });
    }
}
