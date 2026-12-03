// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>
/// Base of the sketch-based host tools (<c>create_floor</c>, <c>create_ceiling</c>, <c>create_roof</c>): outline from points or
/// walls, validated before Revit, type and level resolution, result with area.
/// </summary>
/// <typeparam name="TRequest">Request type.</typeparam>
public abstract class OutlineHostHandler<TRequest> : RevitWriteHandler<TRequest, OutlineHostResult>
    where TRequest : OutlineHostRequest
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    protected OutlineHostHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<OutlineHostResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultOutlineHostResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <summary>Gets the noun used in messages (floor, ceiling, roof).</summary>
    protected abstract string Noun { get; }

    /// <summary>Gets the type group of the default type.</summary>
    protected abstract ElementTypeGroup DefaultTypeGroup { get; }

    /// <summary>Gets the category of the accepted types, for error hints.</summary>
    protected abstract string CategoryId { get; }

    /// <summary>Returns whether <paramref name="type"/> is a type of this element.</summary>
    /// <param name="type">Candidate type.</param>
    protected abstract bool IsAcceptedType(ElementType type);

    /// <summary>Gets the height offset from the level in metres.</summary>
    /// <param name="request">The request.</param>
    protected abstract double OffsetMetres(TRequest request);

    /// <summary>Gets the slope in degrees, or null for elements without slope.</summary>
    /// <param name="request">The request.</param>
    protected virtual double? SlopeDegrees(TRequest request) => null;

    /// <summary>Creates the element inside the transaction.</summary>
    /// <param name="document">Document.</param>
    /// <param name="outline">Outline at the level elevation, internal coordinates.</param>
    /// <param name="level">Level.</param>
    /// <param name="type">Type.</param>
    /// <param name="request">The request.</param>
    protected abstract Element Create(Document document, IReadOnlyList<Curve> outline, Level level, ElementType type, TRequest request);

    /// <summary>Gets the parameter holding the offset from the level.</summary>
    protected abstract BuiltInParameter OffsetParameter { get; }

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<TRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 1,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Create 1 {0} with {1} edges.", Noun, validated.Loop.Count));
    }

    /// <inheritdoc />
    protected override OutlineHostResult Apply(WriteContext<TRequest> context)
    {
        Document document = context.Document.Document;
        TRequest request = context.Request;
        Validated validated = Validate(document, request);
        double offsetFeet = WallSupport.MetresToFeet(OffsetMetres(request));

        Element created = context.Transaction("BIMproxy: create " + Noun, () =>
        {
            Element element;
            try
            {
                element = Create(document, validated.Loop, validated.Level, validated.Type, request);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to create the " + Noun + " from this outline.",
                    "Check that the outline is one simple closed loop (no crossing, no duplicate point) and that the type fits.",
                    ex);
            }

            Parameter? offset = element.get_Parameter(OffsetParameter);
            if (offset is { IsReadOnly: false })
            {
                ParameterWrites.SetParameterOrThrow(offset, offsetFeet, "the offset of the new element");
            }

            document.Regenerate();
            return element;
        });

        context.RecordCreated(created);
        double? areaFeet = created.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble();
        double? area = areaFeet is > 0
            ? Math.Round(UnitUtils.ConvertFromInternalUnits(areaFeet.Value, UnitTypeId.SquareMeters), 3)
            : null;

        return new OutlineHostResult(
            Element: RevitElements.ToRef(created),
            Type: RevitElements.ToRef(validated.Type),
            TypeName: _text.Create(validated.Type.Name, DataClass.Technical),
            Level: RevitElements.ToRef(validated.Level),
            Offset: WallSupport.FeetToRoundedMetres(offsetFeet),
            Area: area,
            EdgeCount: validated.Loop.Count,
            SlopeDegrees: SlopeDegrees(request));
    }

    private Validated Validate(Document document, TRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        ElementType type = ResolveType(document, request.TypeId);
        bool hasOutline = request.Outline is { Count: > 0 };
        bool hasWalls = request.WallIds is { Count: > 0 };
        if (hasOutline == hasWalls)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass either 'outline' or 'wallIds'.",
                "For example {\"outline\": [[0,0],[10,0],[10,8],[0,8]], \"levelId\": 123}.");
        }

        IReadOnlyList<Curve> loop = hasOutline
            ? OutlineSupport.FromPoints(document, request.Outline!, level.Elevation)
            : OutlineSupport.FromWalls(document, request.WallIds!, level.Elevation);
        return new Validated(level, type, loop);
    }

    private ElementType ResolveType(Document document, long? typeId)
    {
        if (typeId is { } id)
        {
            if (id > 0 && document.GetElement(new ElementId(id)) is ElementType given && IsAcceptedType(given))
            {
                return given;
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not a " + Noun + " type of this document.",
                "Call list_types with category '" + CategoryId + "', or omit 'typeId' for the default type.",
                ErrorDetails.Technical(("typeId", id.ToString(CultureInfo.InvariantCulture))));
        }

        // Document.GetDefaultElementTypeId: since Revit 2014.
        ElementId defaultId = document.GetDefaultElementTypeId(DefaultTypeGroup);
        if (document.GetElement(defaultId) is ElementType defaultType && IsAcceptedType(defaultType))
        {
            return defaultType;
        }

        using var collector = new FilteredElementCollector(document);
        return collector.WhereElementIsElementType().OfType<ElementType>().Where(IsAcceptedType).OrderBy(t => t.Name, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model has no " + Noun + " type.",
                "Load or create a " + Noun + " type in Revit first.");
    }

    private sealed record Validated(Level Level, ElementType Type, IReadOnlyList<Curve> Loop);
}

/// <summary>Builds closed outlines in internal coordinates from project points or from walls.</summary>
internal static class OutlineSupport
{
    /// <summary>Builds the outline from points in project coordinates (metres), validated first.</summary>
    /// <param name="document">Document.</param>
    /// <param name="points">Points.</param>
    /// <param name="elevationFeet">Elevation of the outline, internal feet.</param>
    public static IReadOnlyList<Curve> FromPoints(Document document, IReadOnlyList<IReadOnlyList<double>> points, double elevationFeet)
    {
        // Application.ShortCurveTolerance: since Revit 2014.
        double minSegmentMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        IReadOnlyList<Point2D> outline = OutlineValidator.Validate(points, minSegmentMetres);
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;

        var internalPoints = outline
            .Select(p => projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(p.X), WallSupport.MetresToFeet(p.Y), 0)))
            .Select(p => new XYZ(p.X, p.Y, elevationFeet))
            .ToList();
        var curves = new List<Curve>(internalPoints.Count);
        for (int i = 0; i < internalPoints.Count; i++)
        {
            // Line.CreateBound: since Revit 2014.
            curves.Add(Line.CreateBound(internalPoints[i], internalPoints[(i + 1) % internalPoints.Count]));
        }

        return curves;
    }

    /// <summary>Builds the outline from the location lines of walls that form one closed loop.</summary>
    /// <param name="document">Document.</param>
    /// <param name="wallIds">Wall ids, in any order.</param>
    /// <param name="elevationFeet">Elevation of the outline, internal feet.</param>
    public static IReadOnlyList<Curve> FromWalls(Document document, IReadOnlyList<long> wallIds, double elevationFeet)
    {
        if (wallIds.Count < 3 || wallIds.Count > OutlineValidator.MaxPoints)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'wallIds' needs 3 to 200 walls.", "Pass the walls around the shape.");
        }

        var remaining = new List<Curve>(wallIds.Count);
        foreach (long id in wallIds.Distinct())
        {
            if (document.GetElement(new ElementId(id)) is not Wall { Location: LocationCurve { Curve: { } curve } })
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'wallIds' is not a wall with a location line.",
                    "Use query_elements with category 'OST_Walls' to get the wall ids.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            // Curve.CreateTransformed: since Revit 2014. Moves the wall line to the outline elevation.
            remaining.Add(curve.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, elevationFeet - curve.GetEndPoint(0).Z))));
        }

        double tolerance = WallSupport.MetresToFeet(0.01);
        var ordered = new List<Curve> { remaining[0] };
        remaining.RemoveAt(0);
        while (remaining.Count > 0)
        {
            XYZ end = ordered[ordered.Count - 1].GetEndPoint(1);
            int index = remaining.FindIndex(c => c.GetEndPoint(0).DistanceTo(end) < tolerance || c.GetEndPoint(1).DistanceTo(end) < tolerance);
            if (index < 0)
            {
                throw NotClosed();
            }

            Curve next = remaining[index];
            remaining.RemoveAt(index);

            // Curve.CreateReversed: since Revit 2014.
            ordered.Add(next.GetEndPoint(0).DistanceTo(end) < tolerance ? next : next.CreateReversed());
        }

        if (ordered[ordered.Count - 1].GetEndPoint(1).DistanceTo(ordered[0].GetEndPoint(0)) >= tolerance)
        {
            throw NotClosed();
        }

        return ordered;
    }

    private static BimproxyException NotClosed() =>
        new(
            ErrorCodes.InvalidArguments,
            "The walls of 'wallIds' do not form one closed loop (their location lines must meet end to end).",
            "Pass only the walls around the shape, or pass an 'outline' of points instead.");
}
