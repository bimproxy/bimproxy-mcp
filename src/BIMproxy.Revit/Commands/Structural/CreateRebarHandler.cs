// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>create_rebar</c> (structure, Write)</summary>
public sealed class CreateRebarHandler : RevitWriteHandler<CreateRebarRequest, CreateRebarResult>
{
    private const double DefaultCoverMetres = 0.03;
    private const double PerpendicularTolerance = 1e-3;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateRebarHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => StructuralElementTools.CreateRebar;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateRebarRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateRebarRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateRebarResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateRebarResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateRebarRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 rebar set.");
    }

    /// <inheritdoc />
    protected override CreateRebarResult Apply(WriteContext<CreateRebarRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);

        Rebar rebar = context.Transaction("BIMproxy: create rebar", () =>
        {
            Rebar created = CreateRebar(document, v);
            ApplyLayout(created, v);
            document.Regenerate();
            return created;
        });

        context.RecordCreated(rebar);
        return new CreateRebarResult(
            context.Request.Kind,
            RevitElements.ToRef(rebar),
            RevitElements.ToRef(v.Host),
            RevitElements.ToRef(v.BarType),
            _text.Create(v.BarType.Name, DataClass.Technical),
            rebar.Quantity,
            RebarSupport.SpacingMetres(rebar),
            RebarSupport.TotalLengthMetres(rebar));
    }

    private static Rebar CreateRebar(Document document, Validated v)
    {
        try
        {
            if (v.Shape is { } shape)
            {
                return Rebar.CreateFromRebarShape(document, shape, v.BarType, v.Host, v.Origin!, v.Normal, v.YAxis!)
                    ?? throw new BimproxyException(
                        ErrorCodes.RevitFailure,
                        "Revit did not create the rebar.",
                        "Check that the bar type is allowed for the shape and that the host accepts rebar.");
            }

            return RebarCompatibility.CreateFromCurves(document, v.Style, v.BarType, v.Host, v.Normal, v.Curves)
                ?? throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit did not create the rebar.",
                    "Check that the bar lies inside the host and that the bar type suits the shape.");
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to create the rebar in the current state of the model.",
                "Check that the host is a concrete element and that rebar settings exist in the project.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the host, the bar type or the shape of the rebar.",
                "Check the host accepts rebar, the points lie in one plane and the bar is long enough for the bar type.",
                ex);
        }
    }

    private static void ApplyLayout(Rebar rebar, Validated v)
    {
        if (v.Layout is not { } layout)
        {
            return;
        }

        try
        {
            RebarShapeDrivenAccessor accessor = rebar.GetShapeDrivenAccessor();
            if (layout.Count is { } count)
            {
                accessor.SetLayoutAsNumberWithSpacing(count, layout.SpacingFeet, true, true, true);
            }
            else
            {
                accessor.SetLayoutAsMaximumSpacing(layout.SpacingFeet, layout.LengthFeet, true, true, true);
            }
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused the layout of the rebar set.",
                "Check the spacing against the bar diameter and the width of the host.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the spacing, the count or the width of the rebar set.",
                "Use a positive spacing, a count of at least 2 and a width larger than the spacing.",
                ex);
        }
    }

    private Validated Validate(Document document, CreateRebarRequest request)
    {
        bool isStirrups = string.Equals(request.Kind, RebarKinds.Stirrups, StringComparison.Ordinal);
        bool isShape = string.Equals(request.Kind, RebarKinds.Shape, StringComparison.Ordinal);
        if (!isStirrups && !isShape && !string.Equals(request.Kind, RebarKinds.Set, StringComparison.Ordinal))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use 'set', 'stirrups' or 'shape'.");
        }

        Element host = request.HostId > 0 ? document.GetElement(new ElementId(request.HostId)) : null!;
        if (host is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is not an element of this document.", "Pass a beam, column, wall, floor or foundation id.");
        }

        if (!RebarHostData.IsValidHost(host))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The host cannot hold rebar.",
                "Use a structural concrete beam, column, wall, floor or foundation (its material class must be concrete).");
        }

        RebarBarType barType = StructuralElementSupport.ResolveType<RebarBarType>(
            document, request.BarTypeId, "rebar bar type", "barTypeId", "Define rebar bar types in Revit (Structure > Reinforcement Settings) first.");

        if (isShape)
        {
            return ValidateShape(document, request, host, barType);
        }

        return isStirrups ? ValidateStirrups(request, host, barType) : ValidateSet(document, request, host, barType);
    }

    private Validated ValidateShape(Document document, CreateRebarRequest request, Element host, RebarBarType barType)
    {
        RebarShape? shape = request.ShapeId is { } shapeId && shapeId > 0 ? document.GetElement(new ElementId(shapeId)) as RebarShape : null;
        if (shape is null)
        {
            using var collector = new FilteredElementCollector(document);
            List<(string Name, long Id)> shapes = collector.OfClass(typeof(RebarShape)).Cast<RebarShape>()
                .OrderBy(r => r.Name, StringComparer.Ordinal)
                .Select(r => (r.Name, RevitElements.ToInt64(r.Id)))
                .ToList();
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Kind 'shape' needs 'shapeId', the id of a rebar shape of this project.",
                "Pass one of details.availableShapes.",
                new Dictionary<string, BIMproxy.Contracts.Model.ModelText>(StringComparer.Ordinal) { ["availableShapes"] = _text.Create(TypeChoices.Format(shapes), DataClass.Technical) });
        }

        if (request.Origin is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Kind 'shape' needs 'origin'.", "For example \"origin\": [0, 0, 1].");
        }

        XYZ origin = StructuralElementSupport.ToInternalPoint(document, request.Origin, "origin");
        XYZ x = Direction(request.XDirection, "xDirection", XYZ.BasisX);
        XYZ y = Direction(request.YDirection, "yDirection", XYZ.BasisY);
        if (Math.Abs(x.DotProduct(y)) > PerpendicularTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'xDirection' and 'yDirection' must be perpendicular.", "For example [1, 0, 0] and [0, 0, 1].");
        }

        Layout? layout = null;
        if (request.Spacing is not null || request.Count is not null || request.Width is not null)
        {
            layout = ValidateLayout(request);
        }

        return new Validated(host, barType, RebarStyle.Standard, x, [], layout, shape, origin, y);
    }

    private static XYZ Direction(IReadOnlyList<double>? values, string name, XYZ fallback)
    {
        if (values is null)
        {
            return fallback;
        }

        double[] d = StructuralElementSupport.Triple(values, name);
        var vector = new XYZ(d[0], d[1], d[2]);
        if (vector.GetLength() < 1e-9)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + name + "' has no length.", "For example [1, 0, 0].");
        }

        return vector.Normalize();
    }

    private static Layout ValidateLayout(CreateRebarRequest request)
    {
        double spacing = PositiveMetres(request.Spacing, "spacing");
        if ((request.Count is null) == (request.Width is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'count' or 'width' with 'spacing'.", "For example \"count\": 5, \"spacing\": 0.2.");
        }

        if (request.Count is { } count)
        {
            if (count is < 2 or > 500)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'count' must be between 2 and 500.", "For a single bar omit 'count', 'spacing' and 'direction'.");
            }

            return new Layout(count, WallSupport.MetresToFeet(spacing), 0);
        }

        return new Layout(null, WallSupport.MetresToFeet(spacing), WallSupport.MetresToFeet(PositiveMetres(request.Width, "width")));
    }

    private static Validated ValidateSet(Document document, CreateRebarRequest request, Element host, RebarBarType barType)
    {
        if (request.Start is null || request.End is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Kind 'set' needs 'start' and 'end'.", "For example \"start\": [0, 0, 1], \"end\": [4, 0, 1].");
        }

        XYZ start = StructuralElementSupport.ToInternalPoint(document, request.Start, "start");
        XYZ end = StructuralElementSupport.ToInternalPoint(document, request.End, "end");
        Line line = StructuralElementSupport.BoundLine(document, start, end, "bar");
        XYZ along = line.Direction;

        bool distributed = request.Spacing is not null || request.Count is not null || request.Width is not null;
        XYZ normal;
        if (request.Direction is null)
        {
            if (distributed)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'spacing', 'count' and 'width' need 'direction'.", "Pass the direction in which the bars are repeated.");
            }

            normal = Math.Abs(along.Z) < 0.9 ? XYZ.BasisZ.CrossProduct(along).Normalize() : XYZ.BasisX.CrossProduct(along).Normalize();
        }
        else
        {
            double[] d = StructuralElementSupport.Triple(request.Direction, "direction");
            var direction = new XYZ(d[0], d[1], d[2]);
            if (direction.GetLength() < 1e-9)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'direction' has no length.", "For example [0, 1, 0].");
            }

            normal = direction.Normalize();
            if (Math.Abs(normal.DotProduct(along)) > PerpendicularTolerance)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'direction' must be perpendicular to the bar.",
                    "Choose a direction at 90 degrees to the line from 'start' to 'end'.");
            }
        }

        Layout? layout = distributed ? ValidateLayout(request) : null;

        return new Validated(host, barType, RebarStyle.Standard, normal, [line], layout);
    }

    private static Validated ValidateStirrups(CreateRebarRequest request, Element host, RebarBarType barType)
    {
        double spacing = PositiveMetres(request.Spacing, "spacing");
        double cover = request.Cover ?? DefaultCoverMetres;
        if (double.IsNaN(cover) || double.IsInfinity(cover) || cover < 0 || cover > 0.5)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'cover' must be between 0 and 0.5 metres.", "For example 0.03.");
        }

        (XYZ origin, XYZ axis, double length, XYZ u, XYZ v, double uMin, double uMax, double vMin, double vMax) = Section(host);
        double coverFeet = WallSupport.MetresToFeet(cover);
        double width = uMax - uMin - (2 * coverFeet);
        double height = vMax - vMin - (2 * coverFeet);
        double arrayLength = length - (2 * coverFeet);
        double minimum = WallSupport.MetresToFeet(0.02);
        if (width < minimum || height < minimum || arrayLength < minimum)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The cover leaves no room for a stirrup in this host.",
                "Use a smaller 'cover' or a larger host.");
        }

        XYZ o = origin + (axis * coverFeet);
        XYZ p1 = o + (u * (uMin + coverFeet)) + (v * (vMin + coverFeet));
        XYZ p2 = o + (u * (uMax - coverFeet)) + (v * (vMin + coverFeet));
        XYZ p3 = o + (u * (uMax - coverFeet)) + (v * (vMax - coverFeet));
        XYZ p4 = o + (u * (uMin + coverFeet)) + (v * (vMax - coverFeet));
        List<Curve> curves =
        [
            Line.CreateBound(p1, p2),
            Line.CreateBound(p2, p3),
            Line.CreateBound(p3, p4),
            Line.CreateBound(p4, p1),
        ];
        return new Validated(host, barType, RebarStyle.StirrupTie, axis, curves, new Layout(null, WallSupport.MetresToFeet(spacing), arrayLength));
    }

    /// <summary>
    /// Finds the axis of a beam or column and the extents of its section in a frame (u, v) perpendicular to the axis.
    /// </summary>
    private static (XYZ Origin, XYZ Axis, double Length, XYZ U, XYZ V, double UMin, double UMax, double VMin, double VMax) Section(Element host)
    {
        XYZ origin;
        XYZ axis;
        double length;
        if (host.Location is LocationCurve { Curve: Line line })
        {
            origin = line.GetEndPoint(0);
            axis = line.Direction;
            length = line.Length;
        }
        else if (host is FamilyInstance { StructuralType: StructuralType.Column } && host.Location is LocationPoint point
            && host.get_BoundingBox(null) is { } box)
        {
            origin = new XYZ(point.Point.X, point.Point.Y, box.Min.Z);
            axis = XYZ.BasisZ;
            length = box.Max.Z - box.Min.Z;
        }
        else
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Stirrups need a straight beam or a vertical column as host.",
                "Use kind 'set' for walls, floors and foundations.");
        }

        XYZ reference = host is FamilyInstance instance ? instance.GetTransform().BasisX : XYZ.BasisX;
        XYZ u = Math.Abs(axis.Z) > 0.99
            ? Flatten(reference, axis)
            : XYZ.BasisZ.CrossProduct(axis).Normalize();
        XYZ v = axis.CrossProduct(u).Normalize();

        double uMin = double.MaxValue;
        double uMax = double.MinValue;
        double vMin = double.MaxValue;
        double vMax = double.MinValue;
        foreach (XYZ vertex in Vertices(host))
        {
            XYZ relative = vertex - origin;
            double a = relative.DotProduct(u);
            double b = relative.DotProduct(v);
            uMin = Math.Min(uMin, a);
            uMax = Math.Max(uMax, a);
            vMin = Math.Min(vMin, b);
            vMax = Math.Max(vMax, b);
        }

        if (uMin > uMax)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The host has no solid geometry.", "Pick a host with a 3D shape.");
        }

        return (origin, axis, length, u, v, uMin, uMax, vMin, vMax);
    }

    private static XYZ Flatten(XYZ reference, XYZ axis)
    {
        XYZ flat = reference - (axis * reference.DotProduct(axis));
        return flat.GetLength() < 1e-9 ? XYZ.BasisX : flat.Normalize();
    }

    private static IEnumerable<XYZ> Vertices(Element host)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        GeometryElement? geometry = host.get_Geometry(options);
        if (geometry is null)
        {
            yield break;
        }

        foreach (Solid solid in RevitSolids.WithVolume(geometry))
        {
            foreach (Edge edge in solid.Edges)
            {
                using Curve curve = edge.AsCurve();
                yield return curve.GetEndPoint(0);
                yield return curve.GetEndPoint(1);
            }
        }
    }

    private static double PositiveMetres(double? value, string name)
    {
        if (value is not > 0 || double.IsInfinity(value.Value))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + name + "' must be a positive number of metres.",
                "For example 0.2.");
        }

        return value.Value;
    }

    private sealed record Layout(int? Count, double SpacingFeet, double LengthFeet);

    private sealed record Validated(Element Host, RebarBarType BarType, RebarStyle Style, XYZ Normal, IList<Curve> Curves, Layout? Layout, RebarShape? Shape = null, XYZ? Origin = null, XYZ? YAxis = null);
}

/// <summary>Reading helpers shared by the rebar tools.</summary>
internal static class RebarSupport
{
    /// <summary>Gets the layout rule as a snake_case name.</summary>
    public static string LayoutName(Rebar rebar) => rebar.LayoutRule switch
    {
        RebarLayoutRule.Single => "single",
        RebarLayoutRule.FixedNumber => "fixed_number",
        RebarLayoutRule.MaximumSpacing => "maximum_spacing",
        RebarLayoutRule.NumberWithSpacing => "number_with_spacing",
        RebarLayoutRule.MinimumClearSpacing => "minimum_clear_spacing",
        _ => rebar.LayoutRule.ToString().ToLowerInvariant(),
    };

    /// <summary>Gets the spacing in metres for the layouts that have one, else null.</summary>
    public static double? SpacingMetres(Rebar rebar) =>
        rebar.LayoutRule is RebarLayoutRule.MaximumSpacing or RebarLayoutRule.NumberWithSpacing
            ? WallSupport.FeetToRoundedMetres(rebar.MaxSpacing)
            : null;

    /// <summary>Gets the total length of the bars in metres.</summary>
    public static double TotalLengthMetres(Rebar rebar) => WallSupport.FeetToRoundedMetres(rebar.TotalLength);
}
