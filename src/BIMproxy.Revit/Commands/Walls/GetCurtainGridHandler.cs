// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>Handler for <c>get_curtain_grid</c> (architecture, Read): layouts, grid lines, panels and mullions of curtain walls.</summary>
public sealed class GetCurtainGridHandler : RevitToolHandler<GetCurtainGridRequest, GetCurtainGridResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public GetCurtainGridHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CurtainWallTools.GetCurtainGrid;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetCurtainGridRequest> RequestTypeInfo => ContractsJsonContext.Default.GetCurtainGridRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetCurtainGridResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetCurtainGridResult;

    /// <inheritdoc />
    protected override GetCurtainGridResult Execute(ToolCall<GetCurtainGridRequest> toolCall)
    {
        GetCurtainGridRequest request = toolCall.Request;
        if (request.Ids.Count is < 1 or > CurtainWallTools.MaxWalls)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' must hold 1 to " + CurtainWallTools.MaxWalls.ToString(CultureInfo.InvariantCulture) + " curtain wall ids.",
                "Read the walls in several calls.");
        }

        PageWindow window = _paginator.GetWindow(request);
        Document document = toolCall.Document.Document;

        var walls = new List<CurtainWall>();
        var notFound = new List<long>();
        var notCurtain = new List<long>();
        foreach (long id in request.Ids)
        {
            if (id <= 0 || document.GetElement(new ElementId(id)) is not Wall wall)
            {
                notFound.Add(id);
            }
            else if (CurtainWall.TryOpen(wall) is { } curtain)
            {
                walls.Add(curtain);
            }
            else
            {
                notCurtain.Add(id);
            }
        }

        // The page counts panels across the walls, in the order of the request.
        var grids = new List<CurtainGridInfo>(walls.Count);
        int before = 0;
        bool mullionsCut = false;
        foreach (CurtainWall wall in walls)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            int count = CurtainGridReader.PanelCount(wall);
            int skip = Math.Max(0, window.Offset - before);
            int take = Math.Max(0, Math.Min(count, window.Offset + window.Size - before) - skip);
            // The mullions come with a page that holds every panel of the wall: a partial page keeps the answer small.
            bool whole = take == count;
            CurtainGridInfo grid = CurtainGridReader.Read(document, wall, _text, (skip, take), listMullions: whole);
            mullionsCut |= whole && grid.Mullions is null && grid.MullionCount > 0;
            grids.Add(grid);
            before += count;
        }

        if (mullionsCut)
        {
            toolCall.Warn(
                CurtainWallTools.TruncatedWarningCode,
                string.Format(CultureInfo.InvariantCulture, "A wall has more than {0} mullions: they are given as counts by type only.", CurtainWallTools.MaxListedMullions));
        }

        // The panels were cut by hand across the walls; the page of their ordinals gives the cursor of the next one.
        Page<int> ordinals = Paginator.Paginate(Enumerable.Range(0, before).ToList(), window, static i => i);
        return new GetCurtainGridResult(grids, notFound, notCurtain, before, ordinals.NextCursor);
    }
}
