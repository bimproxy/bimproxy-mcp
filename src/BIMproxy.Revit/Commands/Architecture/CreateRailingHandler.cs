// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_railing</c> (architecture, Write): a railing along a path, or on the sides of stairs.</summary>
public sealed class CreateRailingHandler : RevitWriteHandler<CreateRailingRequest, CreateRailingResult>
{
    private const int MaxPoints = 50;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateRailingHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RailingTools.CreateRailing;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateRailingRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateRailingRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateRailingResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateRailingResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateRailingRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(prepared.Host is null ? 1 : 2, 0, 0, DeletedElementKinds.None, prepared.Host is null ? "Create 1 railing along the path." : "Create railings on the stairs.");
    }

    /// <inheritdoc />
    protected override CreateRailingResult Apply(WriteContext<CreateRailingRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        List<Element> created = context.Transaction("BIMproxy: create railing", () =>
        {
            try
            {
                if (prepared.Host is { } host)
                {
                    return Railing.Create(document, host.Id, prepared.Type.Id, prepared.Position)
                        .Select(id => document.GetElement(id))
                        .Where(e => e is not null)
                        .ToList();
                }

                Railing? railing = Railing.Create(document, prepared.Path!, prepared.Type.Id, prepared.Level!.Id);
                return railing is null ? new List<Element>() : new List<Element> { railing };
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused this railing. " + RevitMessage.Of(ex),
                    "Use straight segments that follow each other, or a stairs without railings.",
                    ex);
            }
        });

        if (created.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.RevitFailure, "Revit made no railing.", "Check the path or the stairs, then retry.");
        }

        foreach (Element railing in created)
        {
            context.RecordCreated(railing);
        }

        return new CreateRailingResult(created.Select(RevitElements.ToRef).ToList(), RevitElements.ToRef(prepared.Type), _text.Create(prepared.Type.Name, DataClass.Technical));
    }

    private static Prepared Prepare(Document document, CreateRailingRequest request)
    {
        if ((request.Path is null) == (request.HostId is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give 'path' or 'hostId', one of the two.", "Pass 'path' with 'levelId' for a railing along a line, or 'hostId' for the sides of stairs.");
        }

        ElementType type = (request.TypeId is { } typeId
            ? typeId > 0 ? document.GetElement(new ElementId(typeId)) : null
            : new FilteredElementCollector(document).OfClass(typeof(RailingType)).OrderBy(t => t.Name, StringComparer.Ordinal).FirstOrDefault()) as RailingType
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a railing type of this model.", "Call list_types with category 'OST_StairsRailing', or omit 'typeId'.");

        if (request.HostId is { } hostId)
        {
            Element host = (hostId > 0 ? document.GetElement(new ElementId(hostId)) : null)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is not an element of this document.", "Pass the id of stairs (create_stairs).");
            if (!Railing.IsValidHostForNewRailing(document, host.Id))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The host cannot take a new railing: it is not stairs, or it already has railings.", "Pass stairs without railings, or use 'path'.");
            }

            RailingPlacementPosition position = request.Position == "treads" ? RailingPlacementPosition.Treads : RailingPlacementPosition.Stringer;
            return new Prepared(type, host, position, null, null);
        }

        Level level = WallSupport.ResolveLevel(document, request.LevelId ?? 0, "levelId");
        IReadOnlyList<IReadOnlyList<double>> points = request.Path!;
        double offset = request.Offset ?? 0;
        if (points.Count is < 2 or > MaxPoints || points.Any(p => p is not { Count: 2 } || !CoordinateFrameTransform.IsFinite(p[0]) || !CoordinateFrameTransform.IsFinite(p[1]) || Math.Abs(p[0]) > 100_000 || Math.Abs(p[1]) > 100_000) || !CoordinateFrameTransform.IsFinite(offset) || Math.Abs(offset) > 1000)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'path' must hold 2 to 50 points [x, y] in metres, and 'offset' within 1000 m.", "Pass for example [[0, 0], [6, 0], [6, 4]].");
        }

        double z = level.Elevation + WallSupport.MetresToFeet(offset);
        var loop = new CurveLoop();
        double minimum = document.Application.ShortCurveTolerance;
        for (int i = 0; i + 1 < points.Count; i++)
        {
            XYZ a = StructureSupport.ToInternal(document, points[i][0], points[i][1], z);
            XYZ b = StructureSupport.ToInternal(document, points[i + 1][0], points[i + 1][1], z);
            if (a.DistanceTo(b) < minimum)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "Two consecutive points of 'path' are closer than {0:0.###} m.", UnitUtils.ConvertFromInternalUnits(minimum, UnitTypeId.Meters)),
                    "Pass distinct points.");
            }

            loop.Append(Line.CreateBound(a, b));
        }

        if (!Railing.IsValidPathForRailing(loop))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refuses this path for a railing.", "Use straight segments that follow each other, with at most two meeting at a point.");
        }

        return new Prepared(type, null, RailingPlacementPosition.Stringer, loop, level);
    }

    private sealed record Prepared(ElementType Type, Element? Host, RailingPlacementPosition Position, CurveLoop? Path, Level? Level);
}
