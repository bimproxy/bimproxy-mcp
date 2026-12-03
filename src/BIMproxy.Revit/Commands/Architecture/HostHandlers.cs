// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_floor</c> (architecture, Write).</summary>
public sealed class CreateFloorHandler : OutlineHostHandler<CreateFloorRequest>
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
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
    protected override Element Create(Document document, IReadOnlyList<Curve> outline, Level level, ElementType type, CreateFloorRequest request) =>
        // Floor.Create (structural overload): since Revit 2022.
        Floor.Create(document, [CurveLoop.Create(outline.ToList())], type.Id, level.Id, request.Structural ?? false, null, 0);
}

/// <summary>Handler for <c>create_ceiling</c> (architecture, Write).</summary>
public sealed class CreateCeilingHandler : OutlineHostHandler<CreateCeilingRequest>
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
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
    protected override Element Create(Document document, IReadOnlyList<Curve> outline, Level level, ElementType type, CreateCeilingRequest request) =>
        // Ceiling.Create: since Revit 2022.
        Ceiling.Create(document, [CurveLoop.Create(outline.ToList())], type.Id, level.Id);
}

/// <summary>Handler for <c>create_roof</c> (architecture, Write): footprint roof, flat or with one slope on every edge.</summary>
public sealed class CreateRoofHandler : OutlineHostHandler<CreateRoofRequest>
{
    private const double MaxSlopeDegrees = 70;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateRoofHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services, text)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => HostTools.CreateRoof;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateRoofRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateRoofRequest;

    /// <inheritdoc />
    protected override string Noun => "roof";

    /// <inheritdoc />
    protected override ElementTypeGroup DefaultTypeGroup => ElementTypeGroup.RoofType;

    /// <inheritdoc />
    protected override string CategoryId => "OST_Roofs";

    /// <inheritdoc />
    protected override BuiltInParameter OffsetParameter => BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM;

    /// <inheritdoc />
    protected override bool IsAcceptedType(ElementType type) => type is RoofType;

    /// <inheritdoc />
    protected override double OffsetMetres(CreateRoofRequest request) => request.Offset ?? 0;

    /// <inheritdoc />
    protected override double? SlopeDegrees(CreateRoofRequest request) => Slope(request);

    /// <inheritdoc />
    protected override Element Create(Document document, IReadOnlyList<Curve> outline, Level level, ElementType type, CreateRoofRequest request)
    {
        double slope = Slope(request);
        var footprint = new CurveArray();
        foreach (Curve curve in outline)
        {
            footprint.Append(curve);
        }

        // Creation.Document.NewFootPrintRoof: since Revit 2013. The mapping array must exist before the call (the API throws
        // ArgumentNullException otherwise, although the parameter is declared 'out').
        var edges = new ModelCurveArray();
        FootPrintRoof roof = document.Create.NewFootPrintRoof(footprint, level, (RoofType)type, out edges);
        if (slope > 0)
        {
            // SlopeAngle is a rise over run ratio, not an angle.
            double ratio = Math.Tan(slope * Math.PI / 180);
            foreach (ModelCurve edge in edges)
            {
                // FootPrintRoof.DefinesSlope and SlopeAngle (indexed by footprint edge): since Revit 2013.
                roof.set_DefinesSlope(edge, true);
                roof.set_SlopeAngle(edge, ratio);
            }
        }

        return roof;
    }

    private static double Slope(CreateRoofRequest request)
    {
        double slope = request.SlopeDegrees ?? 0;
        if (double.IsNaN(slope) || slope < 0 || slope > MaxSlopeDegrees)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'slopeDegrees' must be between 0 and 70.",
                "Pass 0 (or omit it) for a flat roof, for example 30 for a pitched roof.");
        }

        return slope;
    }
}
