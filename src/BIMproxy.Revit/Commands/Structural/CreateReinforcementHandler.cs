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
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>create_reinforcement</c> (structure, Write): area, path and fabric reinforcement.</summary>
public sealed class CreateReinforcementHandler : RevitWriteHandler<CreateReinforcementRequest, CreateReinforcementResult>
{
    private const double PlaneTolerance = 1e-3;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateReinforcementHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure3Tools.CreateReinforcement;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateReinforcementRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateReinforcementRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateReinforcementResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateReinforcementResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateReinforcementRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 reinforcement.");
    }

    /// <inheritdoc />
    protected override CreateReinforcementResult Apply(WriteContext<CreateReinforcementRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);
        Element created = context.Transaction("BIMproxy: create reinforcement", () =>
        {
            Element element = Create(document, v);
            document.Regenerate();
            return element;
        });

        context.RecordCreated(created);
        return new CreateReinforcementResult(
            context.Request.Kind,
            RevitElements.ToRef(created),
            RevitElements.ToRef(v.Host),
            RevitElements.ToRef(v.Type),
            _text.Create(v.Type.Name, DataClass.Technical));
    }

    private static Element Create(Document document, Validated v)
    {
        try
        {
            Element? element = v.Kind switch
            {
                ReinforcementKinds.Area => AreaReinforcement.Create(document, v.Host, v.Curves, v.Direction!, v.Type.Id, v.BarType!.Id, ElementId.InvalidElementId),
                ReinforcementKinds.Path => PathReinforcement.Create(document, v.Host, v.Curves, v.Flip, v.Type.Id, v.BarType!.Id, ElementId.InvalidElementId, ElementId.InvalidElementId),
                _ => FabricArea.Create(document, v.Host, [CurveLoop.Create(v.Curves)], v.Direction!, v.Origin!, v.Type.Id, v.SheetType!.Id),
            };
            return element ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the reinforcement.", "Check the host, the outline and the types.");
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to create the reinforcement in the current state of the model.",
                "Check that the host is a structural floor or wall and that rebar settings exist in the project.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the host, the outline or the types of the reinforcement.",
                "Check that the host is a structural floor or wall, the points lie in one plane parallel to a face of the host, and the types are right.",
                ex);
        }
    }

    private static Validated Validate(Document document, CreateReinforcementRequest request)
    {
        string kind = request.Kind;
        if (kind is not (ReinforcementKinds.Area or ReinforcementKinds.Path or ReinforcementKinds.Fabric))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use 'area', 'path' or 'fabric'.");
        }

        Element host = request.HostId > 0 ? document.GetElement(new ElementId(request.HostId)) : null!;
        if (host is not (Floor or Wall))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is not a structural floor or wall of this document.", "Pass a floor or wall id.");
        }

        bool closed = kind != ReinforcementKinds.Path;
        List<XYZ> points = request.Points.Select(p => StructuralElementSupport.ToInternalPoint(document, p, "points")).ToList();
        if (points.Count < (closed ? 3 : 2))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, closed ? "An outline needs at least 3 points." : "A path needs at least 2 points.", "Pass [x, y, z] points in metres.");
        }

        var curves = new List<Curve>(points.Count);
        for (int i = 0; i < points.Count - 1; i++)
        {
            curves.Add(StructuralElementSupport.BoundLine(document, points[i], points[i + 1], "segment"));
        }

        if (closed)
        {
            curves.Add(StructuralElementSupport.BoundLine(document, points[^1], points[0], "segment"));
        }

        XYZ? direction = null;
        if (closed)
        {
            XYZ normal = Normal(points) ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The outline points are aligned.", "Pass a polygon with an area.");
            if (points.Any(p => Math.Abs((p - points[0]).DotProduct(normal)) > PlaneTolerance))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The outline points are not in one plane.", "Pass points of a flat polygon.");
            }

            direction = ((Line)curves[0]).Direction;
            if (request.MajorDirection is not null)
            {
                double[] d = StructuralElementSupport.Triple(request.MajorDirection, "majorDirection");
                var given = new XYZ(d[0], d[1], d[2]);
                if (given.GetLength() < 1e-9 || Math.Abs(given.Normalize().DotProduct(normal)) > PlaneTolerance)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'majorDirection' must be a non-zero direction in the plane of 'points'.", "For example [1, 0, 0] for a horizontal outline.");
                }

                direction = given.Normalize();
            }
        }

        string hint = "Define the types in Revit (Structure > Reinforcement) first.";
        ElementType type = kind switch
        {
            ReinforcementKinds.Area => StructuralElementSupport.ResolveType<AreaReinforcementType>(document, request.TypeId, "area reinforcement type", "typeId", hint),
            ReinforcementKinds.Path => StructuralElementSupport.ResolveType<PathReinforcementType>(document, request.TypeId, "path reinforcement type", "typeId", hint),
            _ => StructuralElementSupport.ResolveType<FabricAreaType>(document, request.TypeId, "fabric area type", "typeId", hint),
        };
        RebarBarType? barType = kind == ReinforcementKinds.Fabric
            ? null
            : StructuralElementSupport.ResolveType<RebarBarType>(document, request.BarTypeId, "rebar bar type", "barTypeId", "Define rebar bar types in Revit (Structure > Reinforcement Settings) first.");
        FabricSheetType? sheetType = kind == ReinforcementKinds.Fabric
            ? StructuralElementSupport.ResolveType<FabricSheetType>(document, request.SheetTypeId, "fabric sheet type", "sheetTypeId", "Define fabric sheet types in Revit (Structure > Reinforcement Settings) first.")
            : null;
        return new Validated(kind, host, curves, direction, closed ? points[0] : null, type, barType, sheetType, request.Flip ?? false);
    }

    /// <summary>Gets the unit normal of a polygon, or null when its points are aligned.</summary>
    private static XYZ? Normal(List<XYZ> points)
    {
        for (int i = 1; i < points.Count - 1; i++)
        {
            XYZ cross = (points[i] - points[0]).CrossProduct(points[i + 1] - points[0]);
            if (cross.GetLength() > 1e-6)
            {
                return cross.Normalize();
            }
        }

        return null;
    }

    private sealed record Validated(
        string Kind,
        Element Host,
        List<Curve> Curves,
        XYZ? Direction,
        XYZ? Origin,
        ElementType Type,
        RebarBarType? BarType,
        FabricSheetType? SheetType,
        bool Flip);
}
