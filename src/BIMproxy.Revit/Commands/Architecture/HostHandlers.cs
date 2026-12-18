// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_floor</c> (architecture, Write).</summary>
public sealed class CreateFloorHandler : OutlineHostHandler<CreateFloorRequest>
{
    /// <summary>Initializes a new instance.</summary>
    public CreateFloorHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services, text)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => HostTools.CreateFloor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateFloorRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateFloorRequest;

    /// <inheritdoc />
    protected override string Noun => "floor";

    /// <inheritdoc />
    protected override ElementTypeGroup DefaultTypeGroup => ElementTypeGroup.FloorType;

    /// <inheritdoc />
    protected override string CategoryId => "OST_Floors";

    /// <inheritdoc />
    protected override BuiltInParameter OffsetParameter => BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM;

    /// <inheritdoc />
    protected override bool IsAcceptedType(ElementType type) => type is FloorType { IsFoundationSlab: false };

    /// <inheritdoc />
    protected override double OffsetMetres(CreateFloorRequest request) => request.Offset ?? 0;

    /// <inheritdoc />
    protected override Element Create(Document document, IReadOnlyList<IReadOnlyList<Curve>> loops, Level level, ElementType type, CreateFloorRequest request)
    {
        Line? arrow = null;
        double radians = 0;
        if (request.SlopeArrow is { } slope)
        {
            if (slope.Start is not { Count: 2 } || slope.End is not { Count: 2 } || slope.Start.Concat(slope.End).Any(v => !CoordinateFrameTransform.IsFinite(v) || Math.Abs(v) > 100_000)
                || !CoordinateFrameTransform.IsFinite(slope.Degrees) || slope.Degrees is <= 0 or > 45)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'slopeArrow' needs 'start' and 'end' points [x, y] in metres and 'degrees' above 0 up to 45.", "Pass for example {\"start\": [0,0], \"end\": [5,0], \"degrees\": 3}.");
            }

            double z = loops[0][0].GetEndPoint(0).Z;
            XYZ start = StructureSupport.ToInternal(document, slope.Start[0], slope.Start[1], z);
            XYZ end = StructureSupport.ToInternal(document, slope.End[0], slope.End[1], z);
            if (start.DistanceTo(end) < document.Application.ShortCurveTolerance)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The slope arrow is too short.", "Pass a start and an end that are further apart.");
            }

            arrow = Line.CreateBound(start, end);
            radians = slope.Degrees * Math.PI / 180;
        }

        return Floor.Create(document, loops.Select(loop => CurveLoop.Create(loop.ToList())).ToList(), type.Id, level.Id, request.Structural ?? false, arrow, radians);
    }
}

/// <summary>Handler for <c>create_ceiling</c> (architecture, Write).</summary>
public sealed class CreateCeilingHandler : OutlineHostHandler<CreateCeilingRequest>
{
    /// <summary>Initializes a new instance.</summary>
    public CreateCeilingHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services, text)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => HostTools.CreateCeiling;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateCeilingRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateCeilingRequest;

    /// <inheritdoc />
    protected override string Noun => "ceiling";

    /// <inheritdoc />
    protected override ElementTypeGroup DefaultTypeGroup => ElementTypeGroup.CeilingType;

    /// <inheritdoc />
    protected override string CategoryId => "OST_Ceilings";

    /// <inheritdoc />
    protected override BuiltInParameter OffsetParameter => BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM;

    /// <inheritdoc />
    protected override bool IsAcceptedType(ElementType type) => type is CeilingType;

    /// <inheritdoc />
    protected override double OffsetMetres(CreateCeilingRequest request) => request.Offset;

    /// <inheritdoc />
    protected override Element Create(Document document, IReadOnlyList<IReadOnlyList<Curve>> loops, Level level, ElementType type, CreateCeilingRequest request) =>
        Ceiling.Create(document, loops.Select(loop => CurveLoop.Create(loop.ToList())).ToList(), type.Id, level.Id);
}
