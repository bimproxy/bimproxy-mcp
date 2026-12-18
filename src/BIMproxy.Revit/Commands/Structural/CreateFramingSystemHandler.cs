// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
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
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>create_framing_system</c> (structure, Write): beam systems and trusses.</summary>
public sealed class CreateFramingSystemHandler : RevitWriteHandler<CreateFramingSystemRequest, CreateFramingSystemResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateFramingSystemHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure3Tools.CreateFramingSystem;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateFramingSystemRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateFramingSystemRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateFramingSystemResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateFramingSystemResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateFramingSystemRequest> context)
    {
        Validated v = Validate(context.Document.Document, context.Request);
        return v.IsTruss
            ? new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 truss.")
            : new WritePlan(v.ExpectedBeams, 0, 0, DeletedElementKinds.None, "Create 1 beam system with " + v.ExpectedBeams.ToString(CultureInfo.InvariantCulture) + " beam(s).");
    }

    /// <inheritdoc />
    protected override CreateFramingSystemResult Apply(WriteContext<CreateFramingSystemRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);
        var created = new List<Element>(2);
        Element system = context.Transaction("BIMproxy: create framing system", () =>
        {
            created.Clear();
            Element element = v.IsTruss ? CreateTruss(document, v, created) : CreateBeamSystem(document, v);
            document.Regenerate();
            created.Add(element);
            return element;
        });

        foreach (Element element in created)
        {
            context.RecordCreated(element);
        }

        int members = system is Truss truss ? truss.Members.Count : ((BeamSystem)system).GetBeamIds().Count;
        return new CreateFramingSystemResult(
            context.Request.Kind,
            RevitElements.ToRef(system),
            RevitElements.ToRef(v.Type),
            _text.Create(v.Type.Name, DataClass.Technical),
            members);
    }

    private static Truss CreateTruss(Document document, Validated v, List<Element> created)
    {
        try
        {
            var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, v.Elevation));
            SketchPlane sketchPlane = SketchPlane.Create(document, plane);
            created.Add(sketchPlane);
            return Truss.Create(document, v.Type.Id, sketchPlane.Id, v.Curves[0]);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit did not create the truss.",
                "Check that the truss type has its family loaded and that the line is long enough for it.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the truss type or the line of the truss.",
                "Pass a truss type of the project and two distinct points.",
                ex);
        }
    }

    private static BeamSystem CreateBeamSystem(Document document, Validated v)
    {
        try
        {
            StructureSupport.Activate((FamilySymbol)v.Type);
            BeamSystem system = BeamSystem.Create(document, v.Curves, v.Level, v.DirectionEdge, false);
            system.BeamType = (FamilySymbol)v.Type;
            system.LayoutRule = v.Count is { } count
                ? new LayoutRuleFixedNumber(count)
                : new LayoutRuleFixedDistance(v.SpacingFeet, BeamSystemJustifyType.Center);
            return system;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the outline or the layout of the beam system.",
                "Use a closed outline of straight edges, a level with a plan view, and a spacing that fits the outline.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit did not create the beam system.",
                "Check the beam type and that the outline is a simple closed polygon.",
                ex);
        }
    }

    private static Validated Validate(Document document, CreateFramingSystemRequest request)
    {
        bool isTruss = string.Equals(request.Kind, FramingSystemKinds.Truss, StringComparison.Ordinal);
        if (!isTruss && !string.Equals(request.Kind, FramingSystemKinds.BeamSystem, StringComparison.Ordinal))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use 'beam_system' or 'truss'.");
        }

        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        double offset = request.Offset ?? 0;
        if (double.IsNaN(offset) || double.IsInfinity(offset))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' must be a finite number of metres.", "For example 0.5.");
        }

        if (!isTruss && request.Offset is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' applies to trusses only.", "A beam system lies on its level; edit its elevation in Revit.");
        }

        double elevation = level.Elevation + WallSupport.MetresToFeet(offset);
        List<XYZ> points = request.Points.Select(p => StructureSupport.ToInternal(document, p, elevation)).ToList();
        var curves = new List<Curve>(points.Count);
        if (isTruss)
        {
            if (points.Count != 2 || request.Spacing is not null || request.Count is not null || request.DirectionEdge is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A truss takes exactly 2 'points' and no spacing, count or directionEdge.", "For example \"points\": [[0, 0], [8, 0]].");
            }

            curves.Add(StructuralElementSupport.BoundLine(document, points[0], points[1], "truss"));
            FamilySymbol truss = StructureSupport.ResolveSymbol(document, request.TypeId, BuiltInCategory.OST_Truss, "truss");
            return new Validated(true, curves, level, elevation, truss, 0, 0, null, 1);
        }

        if (points.Count < 3)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A beam system needs an outline of at least 3 points.", "Pass the corners of a closed polygon.");
        }

        for (int i = 0; i < points.Count; i++)
        {
            curves.Add(StructuralElementSupport.BoundLine(document, points[i], points[(i + 1) % points.Count], "edge"));
        }

        int edge = request.DirectionEdge ?? 0;
        if (edge < 0 || edge >= curves.Count)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'directionEdge' is not an edge of the outline.", "Use 0 to " + (curves.Count - 1) + ".");
        }

        if ((request.Spacing is null) == (request.Count is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'spacing' or 'count'.", "For example \"spacing\": 1.5.");
        }

        double spacingFeet = 0;
        int expected;
        if (request.Count is { } count)
        {
            if (count is < 1 or > BeamSystemLayout.MaxBeams)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'count' must be between 1 and 200.", "For example 6.");
            }

            expected = count;
        }
        else if (request.Spacing is not > 0 || double.IsInfinity(request.Spacing.Value))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'spacing' must be a positive number of metres.", "For example 1.5.");
        }
        else
        {
            spacingFeet = WallSupport.MetresToFeet(request.Spacing.Value);
            expected = BeamSystemLayout.ExpectedBeams(points.Select(static p => (p.X, p.Y)).ToList(), edge, spacingFeet);
            if (expected > BeamSystemLayout.MaxBeams)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'spacing' would lay out about " + expected.ToString(CultureInfo.InvariantCulture) + " beams; a beam system holds at most " + BeamSystemLayout.MaxBeams.ToString(CultureInfo.InvariantCulture) + ".",
                    "Use a larger 'spacing', or split the outline into several beam systems.",
                    ErrorDetails.Technical(
                        ("expectedBeams", expected.ToString(CultureInfo.InvariantCulture)),
                        ("maxBeams", BeamSystemLayout.MaxBeams.ToString(CultureInfo.InvariantCulture))));
            }
        }

        FamilySymbol beam = StructureSupport.ResolveSymbol(document, request.TypeId, BuiltInCategory.OST_StructuralFraming, "structural framing");
        return new Validated(false, curves, level, elevation, beam, edge, spacingFeet, request.Count, expected);
    }

    private sealed record Validated(bool IsTruss, List<Curve> Curves, Level Level, double Elevation, ElementType Type, int DirectionEdge, double SpacingFeet, int? Count, int ExpectedBeams);
}
