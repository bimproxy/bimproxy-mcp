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
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary><c>get_sketch</c>: the loops of the sketch of 1 to 20 elements, in the requested coordinate frame.</summary>
public sealed class GetSketchHandler : RevitToolHandler<GetSketchRequest, GetSketchResult>
{
    // Safe without locks: Execute runs sequentially on Revit's UI thread and Units is read right after it.
    private UnitsInfo _currentUnits = UnitsInfo.MetresProject;

    /// <summary>Initializes a new instance.</summary>
    public GetSketchHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetSketchTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetSketchRequest> RequestTypeInfo => ContractsJsonContext.Default.GetSketchRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetSketchResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetSketchResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => _currentUnits;

    /// <inheritdoc />
    protected override GetSketchResult Execute(ToolCall<GetSketchRequest> toolCall)
    {
        GetSketchRequest request = toolCall.Request;
        ValidateIds(request.Ids);
        string frameName = CoordinateFrameResolver.ParseFrame(request.Frame);

        Document doc = toolCall.Document.Document;
        ResolvedCoordinateFrame frame = CoordinateFrameResolver.Resolve(doc, frameName, toolCall.Egress.Level);
        _currentUnits = frame.EnvelopeUnits;

        var elements = new List<SketchItem>(request.Ids.Count);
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

            SketchItem item = ToItem(element, SketchReader.Read(doc, element), frame);
            if (item.Truncated == true)
            {
                truncatedCount++;
            }

            elements.Add(item);
        }

        if (truncatedCount > 0)
        {
            toolCall.Warn(
                GetElementGeometryTool.TruncatedWarningCode,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} element(s) exceeded {1} curves and were truncated.",
                    truncatedCount,
                    GetSketchTool.MaxCurvesPerElement));
        }

        return new GetSketchResult(frame.Frame, frame.GeometryUnits, elements, notFound);
    }

    internal static SketchItem ToItem(Element element, SketchReading reading, ResolvedCoordinateFrame frame)
    {
        ElementRef reference = RevitElements.ToRef(element);
        if (reading.Content is not { } content)
        {
            string reason = reading.Absence switch
            {
                SketchAbsence.ElementType => SketchUnavailableReasons.ElementType,
                SketchAbsence.NoSketch => SketchUnavailableReasons.NoSketch,
                _ => SketchUnavailableReasons.NotSketchBased,
            };

            // A wall without profile still has a kind; every other element without sketch has none.
            return new SketchItem(reference, element is Wall ? SketchKinds.WallProfile : null, null, null, null, reason);
        }

        var loops = new List<IReadOnlyList<SketchCurve>>(content.Loops.Count);
        int count = 0;
        bool truncated = false;
        foreach (IReadOnlyList<SketchEdge> loop in content.Loops)
        {
            var curves = new List<SketchCurve>(loop.Count);
            foreach (SketchEdge edge in loop)
            {
                if (count >= GetSketchTool.MaxCurvesPerElement)
                {
                    truncated = true;
                    break;
                }

                curves.Add(ToCurve(edge, frame));
                count++;
            }

            if (curves.Count > 0)
            {
                loops.Add(curves);
            }

            if (truncated)
            {
                break;
            }
        }

        SketchPlaneInfo? plane = content.Plane is { } p
            ? new SketchPlaneInfo(Point(p.Origin, frame), Direction(p.Normal, frame))
            : null;
        long? levelId = content.LevelId is { } level ? RevitElements.ToInt64(level) : null;
        return new SketchItem(reference, KindName(content.Kind), levelId, plane, loops, Truncated: truncated ? true : null);
    }

    private static SketchCurve ToCurve(SketchEdge edge, ResolvedCoordinateFrame frame)
    {
        Curve curve = edge.Curve;
        double[] start = Point(curve.GetEndPoint(0), frame);
        double[] end = Point(curve.GetEndPoint(1), frame);
        double? slope = edge.SlopeRatio is { } ratio ? Quantities.RoundNumber(Math.Atan(ratio) * 180 / Math.PI) : null;
        double? overhang = edge.OverhangFeet is { } feet ? RevitUnits.ToRoundedMetres(feet) : null;

        return curve switch
        {
            Line => new SketchCurve(CurveKinds.Line, start, end, DefinesSlope: edge.DefinesSlope, SlopeDegrees: slope, Overhang: overhang),
            Arc arc => new SketchCurve(
                CurveKinds.Arc,
                start,
                end,
                Center: Point(arc.Center, frame),
                Radius: RevitUnits.ToRoundedMetres(arc.Radius),
                Through: Point(arc.Evaluate(0.5, normalized: true), frame),
                DefinesSlope: edge.DefinesSlope,
                SlopeDegrees: slope,
                Overhang: overhang),
            _ => new SketchCurve(
                SketchCurveKinds.Curve,
                start,
                end,
                Through: Point(curve.Evaluate(0.5, normalized: true), frame),
                DefinesSlope: edge.DefinesSlope,
                SlopeDegrees: slope,
                Overhang: overhang),
        };
    }

    private static double[] Point(XYZ internalFeet, ResolvedCoordinateFrame frame)
    {
        Point3D point = ResolvedCoordinateFrame.FeetToRoundedMetres(frame.InternalToFrame.OfPoint(internalFeet));
        return [point.X, point.Y, point.Z];
    }

    private static double[] Direction(XYZ internalDirection, ResolvedCoordinateFrame frame)
    {
        XYZ rotated = frame.InternalToFrame.OfVector(internalDirection).Normalize();
        return [Quantities.RoundNumber(rotated.X), Quantities.RoundNumber(rotated.Y), Quantities.RoundNumber(rotated.Z)];
    }

    private static string KindName(SketchKind kind) => kind switch
    {
        SketchKind.Floor => SketchKinds.Floor,
        SketchKind.Ceiling => SketchKinds.Ceiling,
        SketchKind.RoofFootprint => SketchKinds.RoofFootprint,
        SketchKind.RoofExtrusion => SketchKinds.RoofExtrusion,
        SketchKind.WallProfile => SketchKinds.WallProfile,
        SketchKind.Toposolid => SketchKinds.Toposolid,
        SketchKind.ToposolidSubdivision => SketchKinds.ToposolidSubdivision,
        SketchKind.FilledRegion => SketchKinds.FilledRegion,
        _ => SketchKinds.Other,
    };

    private static void ValidateIds(IReadOnlyList<long>? ids)
    {
        if (ids is null || ids.Count < 1 || ids.Count > GetSketchTool.MaxBatchSize)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'ids' must contain between 1 and {0} items.", GetSketchTool.MaxBatchSize),
                "Pass between 1 and 20 element ids per call and split larger lists across several calls.");
        }
    }
}
