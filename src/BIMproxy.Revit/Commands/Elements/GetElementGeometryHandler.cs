// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// <c>get_element_geometry</c>: reads compact geometry summaries (bounding box, location, or simplified coarse curves without
/// meshes/faces) for 1 to 50 elements in an explicit coordinate frame.
/// </summary>
public sealed class GetElementGeometryHandler : RevitToolHandler<GetElementGeometryRequest, GetElementGeometryResult>
{
    // Safe without locks: RevitToolHandler.Execute runs synchronously and sequentially on Revit's single UI thread, and reads
    // Units immediately after Execute(toolCall) returns.
    private UnitsInfo _currentUnits = UnitsInfo.MetresProject;

    /// <summary>Initializes a new instance.</summary>
    public GetElementGeometryHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetElementGeometryTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetElementGeometryRequest> RequestTypeInfo => ContractsJsonContext.Default.GetElementGeometryRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetElementGeometryResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetElementGeometryResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => _currentUnits;

    /// <inheritdoc />
    protected override GetElementGeometryResult Execute(ToolCall<GetElementGeometryRequest> toolCall)
    {
        GetElementGeometryRequest request = toolCall.Request;
        ValidateIds(request.Ids);
        string frameName = CoordinateFrameResolver.ParseFrame(request.Frame);
        string detail = ParseDetail(request.Detail);
        int maxCurves = ParseMaxCurves(request.MaxCurvesPerElement);
        int maxFaces = FaceMeasures.FacesPerElement(
            ParseMaxFaces(request.MaxFacesPerElement),
            request.Ids.Count,
            GetElementGeometryTool.MaxFacesPerCall);

        LinkedModel? link = LinkedModel.ResolveOptional(toolCall.Document.Document, request.LinkInstanceId);
        ResolvedCoordinateFrame frame = CoordinateFrameResolver.Resolve(toolCall.Document.Document, frameName, toolCall.Egress.Level);
        _currentUnits = frame.EnvelopeUnits;
        Document doc = toolCall.Document.Document;
        if (link is not null)
        {
            doc = link.Document;
            frame = frame.ForLink(link.ToHost);
        }

        var elements = new List<ElementGeometryItem>(request.Ids.Count);
        var notFound = new List<long>();
        int truncatedCount = 0;

        foreach (long id in request.Ids)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            Element? element = id > 0 ? doc.GetElement(new ElementId(id)) : null;
            if (element is null)
            {
                notFound.Add(id);
                continue;
            }

            ElementGeometrySummary? summary = ElementGeometryExtractor.Extract(
                element,
                frame,
                detail,
                maxCurves,
                maxFaces,
                out bool truncated,
                out string? reason);

            if (truncated)
            {
                truncatedCount++;
            }

            elements.Add(new ElementGeometryItem(RevitElements.ToRef(element), summary, reason, link?.InstanceId));
        }

        if (truncatedCount > 0)
        {
            toolCall.Warn(
                GetElementGeometryTool.TruncatedWarningCode,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} element(s) exceeded the limit ({1}) and were truncated.",
                    truncatedCount,
                    string.Equals(detail, GeometryDetailLevels.Faces, StringComparison.Ordinal) ? "maxFacesPerElement " + maxFaces : "maxCurvesPerElement " + maxCurves));
        }

        // The ids of a link are not ids of the host: highlighting them would select other elements.
        if (link is null)
        {
            toolCall.RecordLiveViewHighlight(LiveViewSelector.SelectForRead(
                Descriptor.Name,
                elements.ConvertAll(static e => e.Element)));
        }

        return new GetElementGeometryResult(frame.Frame, frame.GeometryUnits, elements, notFound);
    }

    private static void ValidateIds(IReadOnlyList<long>? ids)
    {
        if (ids is null || ids.Count < 1 || ids.Count > GetElementGeometryTool.MaxBatchSize)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'ids' must contain between 1 and {0} items.", GetElementGeometryTool.MaxBatchSize),
                "Pass between 1 and 50 element ids per call and split larger lists across multiple calls.");
        }
    }

    private static string ParseDetail(string? rawDetail)
    {
        if (rawDetail is null)
        {
            return GeometryDetailLevels.Box;
        }

        string trimmed = rawDetail.Trim();
        if (string.Equals(trimmed, GeometryDetailLevels.Box, StringComparison.OrdinalIgnoreCase))
        {
            return GeometryDetailLevels.Box;
        }

        if (string.Equals(trimmed, GeometryDetailLevels.Location, StringComparison.OrdinalIgnoreCase))
        {
            return GeometryDetailLevels.Location;
        }

        if (string.Equals(trimmed, GeometryDetailLevels.Curves, StringComparison.OrdinalIgnoreCase))
        {
            return GeometryDetailLevels.Curves;
        }

        if (string.Equals(trimmed, GeometryDetailLevels.Faces, StringComparison.OrdinalIgnoreCase))
        {
            return GeometryDetailLevels.Faces;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Invalid geometry detail level.",
            "Use 'box' (default), 'location', 'curves', or 'faces'.",
            ErrorDetails.Technical(("detail", rawDetail)));
    }

    private static int ParseMaxCurves(int? rawMaxCurves)
    {
        if (rawMaxCurves is null)
        {
            return GetElementGeometryTool.DefaultMaxCurvesPerElement;
        }

        int value = rawMaxCurves.Value;
        if (value < 1 || value > GetElementGeometryTool.MaxCurvesPerElementLimit)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'maxCurvesPerElement' must be between 1 and {0}.",
                    GetElementGeometryTool.MaxCurvesPerElementLimit),
                "Pass an integer between 1 and 2000, or omit 'maxCurvesPerElement' to use the default (200).");
        }

        return value;
    }

    private static int ParseMaxFaces(int? rawMaxFaces)
    {
        if (rawMaxFaces is null)
        {
            return GetElementGeometryTool.DefaultMaxFacesPerElement;
        }

        int value = rawMaxFaces.Value;
        if (value < 1 || value > GetElementGeometryTool.MaxFacesPerElementLimit)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'maxFacesPerElement' must be between 1 and {0}.",
                    GetElementGeometryTool.MaxFacesPerElementLimit),
                "Pass an integer between 1 and 400, or omit 'maxFacesPerElement' to use the default (40).");
        }

        return value;
    }
}
