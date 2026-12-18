// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;

namespace BIMproxy.Revit.Commands.Vision;

/// <summary>Handler for <c>create_section</c>.</summary>
public sealed class CreateSectionHandler : RevitToolHandler<CreateSectionRequest, CaptureResult>
{
    private const int MaxElements = 50;
    private const double DefaultDepthMetres = 3.0;
    private const int DefaultScale = 50;

    private readonly ViewCapturer _capturer;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateSectionHandler(ToolHandlerServices services, ViewCapturer capturer, ModelTextFactory text)
        : base(services)
    {
        _capturer = capturer;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CreateSectionTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateSectionRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateSectionRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<CaptureResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseCaptureResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override CaptureResult Execute(ToolCall<CreateSectionRequest> toolCall)
    {
        CreateSectionRequest request = toolCall.Request;
        int width = ViewCapturer.ValidateWidth(request.Width);
        double depth = request.Depth ?? DefaultDepthMetres;
        if (depth < 0.1 || depth > 100)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'depth' must be between 0.1 and 100 metres.", "Retry with a depth in range, or omit it (default 3 m).");
        }

        int scale = request.Scale ?? DefaultScale;
        if (scale < 10 || scale > 1000)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'scale' must be between 10 and 1000.", "Retry with a scale in range, or omit it (default 50).");
        }

        Document document = toolCall.Document.Document;
        SectionVolume volume = ResolveVolume(document, request, VisionGeometry.Feet(depth));
        BoundingBox3D box = VisionViews.WorldBox(document, volume);
        ViewFamilyType type = request.ViewFamilyTypeId is null
            ? (ViewFamilyType)document.GetElement(VisionGeometry.ViewFamilyTypeOf(document, ViewFamily.Section))
            : ViewWriteHelpers.ResolveViewFamilyType(document, request.ViewFamilyTypeId, _text, ViewFamily.Section, ViewFamily.Detail);
        bool detail = type.ViewFamily == ViewFamily.Detail;

        if (!request.Permanent || request.DryRun)
        {
            var temporary = new CapturedView(null, null, (detail ? ViewType.Detail : ViewType.Section).ToString(), scale, Temporary: true);
            return _capturer.Capture(toolCall, width, doc => new PreparedView(VisionViews.CreateSection(doc, volume, scale, type), temporary, SectionBox: box));
        }

        string prefix = detail ? "BIMproxy Detail" : "BIMproxy Section";
        ElementId id = VisionViews.CreatePermanent(document, toolCall.ToolName, prefix, doc => VisionViews.CreateSection(doc, volume, scale, type));
        CapturedView description = CaptureViewHandler.Describe((View)document.GetElement(id), _text);
        return _capturer.Capture(toolCall, width, doc => new PreparedView((View)doc.GetElement(id), description, SectionBox: box));
    }

    private static SectionVolume ResolveVolume(Document document, CreateSectionRequest request, double depth)
    {
        if ((request.Ids is null) == (request.Line is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give either 'ids' or 'line', not both and not neither.", "Pass element ids from query_elements, or a line in project coordinates.");
        }

        if (request.Line is { } line)
        {
            if (line.Start.Count != 2 || line.End.Count != 2)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'line.start' and 'line.end' need 2 coordinates [x, y].", "Fix the line and retry.");
            }

            XYZ start = VisionGeometry.ProjectToInternal(document, line.Start[0], line.Start[1], 0);
            XYZ end = VisionGeometry.ProjectToInternal(document, line.End[0], line.End[1], 0);
            if (start.DistanceTo(end) < VisionGeometry.Feet(0.1))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The section line is shorter than 0.1 m.", "Give two points at least 0.1 m apart.");
            }

            (double bottom, double top) = LevelRange(document);
            return Volume(start, end, bottom, top, depth, endExtension: 0);
        }

        IReadOnlyList<Element> elements = VisionGeometry.ResolveElements(document, request.Ids, MaxElements);
        (XYZ min, XYZ max) = VisionGeometry.UnionBox(elements, 0);
        double zMin = min.Z - VisionGeometry.Feet(0.5);
        double zMax = max.Z + VisionGeometry.Feet(0.5);

        if (elements.Count == 1 && elements[0] is Wall { Location: LocationCurve { Curve: Line wallLine } } wall)
        {
            // Cross-section of the wall: cut across it at its middle, looking along the wall for 'depth'.
            XYZ middle = wallLine.Evaluate(0.5, normalized: true);
            XYZ along = new XYZ(wallLine.Direction.X, wallLine.Direction.Y, 0).Normalize();
            XYZ across = new XYZ(-along.Y, along.X, 0);
            double half = (wall.Width / 2) + VisionGeometry.Feet(1.5);
            return Volume(middle - (across * half), middle + (across * half), zMin, zMax, depth, endExtension: 0);
        }

        // Along the longest horizontal side of the elements' box, through its centre.
        XYZ centre = (min + max) / 2;
        bool alongX = max.X - min.X >= max.Y - min.Y;
        double halfLength = (alongX ? max.X - min.X : max.Y - min.Y) / 2;
        XYZ axis = alongX ? XYZ.BasisX : XYZ.BasisY;
        return Volume(centre - (axis * halfLength), centre + (axis * halfLength), zMin, zMax, depth, endExtension: VisionGeometry.Feet(1));
    }

    private static SectionVolume Volume(XYZ start, XYZ end, double bottom, double top, double depth, double endExtension)
    {
        XYZ flatStart = new(start.X, start.Y, 0);
        XYZ flatEnd = new(end.X, end.Y, 0);
        XYZ direction = (flatEnd - flatStart).Normalize();
        XYZ middle = (flatStart + flatEnd) / 2;

        // BasisZ points towards the viewer: the viewer stands on the right of start->end and looks to its left.
        var transform = Transform.Identity;
        transform.Origin = middle;
        transform.BasisX = direction;
        transform.BasisY = XYZ.BasisZ;
        transform.BasisZ = direction.CrossProduct(XYZ.BasisZ);

        double half = (flatStart.DistanceTo(flatEnd) / 2) + endExtension;
        var box = new BoundingBoxXYZ
        {
            Transform = transform,
            Min = new XYZ(-half, bottom, -depth),
            Max = new XYZ(half, top, 0),
        };
        return new SectionVolume(box);
    }

    private static (double Bottom, double Top) LevelRange(Document document)
    {
        using var elementCollector1 = new FilteredElementCollector(document);
        List<double> elevations = elementCollector1
            .OfClass(typeof(Level))
            .Cast<Level>()
            .Select(l => l.Elevation)
            .ToList();
        if (elevations.Count == 0)
        {
            return (VisionGeometry.Feet(-1), VisionGeometry.Feet(10));
        }

        return (elevations.Min() - VisionGeometry.Feet(1), Math.Max(elevations.Max(), elevations.Min() + VisionGeometry.Feet(3)) + VisionGeometry.Feet(3));
    }
}
