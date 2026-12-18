// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Grids;

/// <summary>Handler for <c>list_grids</c>.</summary>
public sealed class ListGridsHandler : RevitToolHandler<ListGridsRequest, Page<GridInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ListGridsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListGridsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListGridsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListGridsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<GridInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageGridInfo;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<GridInfo> Execute(ToolCall<ListGridsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document doc = toolCall.Document.Document;

        using var elementCollector1 = new FilteredElementCollector(doc);
        List<Grid> grids = elementCollector1
            .OfClass(typeof(Grid))
            .Cast<Grid>()
            .OrderBy(grid => grid.Name, StringComparer.Ordinal)
            .ThenBy(grid => RevitElements.ToInt64(grid.Id))
            .ToList();

        XYZ baseFeet = BasePoint.GetProjectBasePoint(doc)?.Position ?? XYZ.Zero;
        return Paginator.Paginate(grids, window, grid => new GridInfo(
            RevitElements.ToRef(grid),
            _text.Create(grid.Name, DataClass.Technical),
            grid.IsCurved,
            Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(grid.Curve.Length, UnitTypeId.Meters)),
            MultiSegmentGrid.GetMultiSegementGridId(grid) is { } chain && chain != ElementId.InvalidElementId ? RevitElements.ToInt64(chain) : null,
            CreateGridHandler.ExtentMetres(grid, baseFeet, top: false),
            CreateGridHandler.ExtentMetres(grid, baseFeet, top: true)));
    }
}
