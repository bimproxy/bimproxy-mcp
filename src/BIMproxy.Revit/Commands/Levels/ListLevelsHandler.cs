// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Levels;

/// <summary><c>list_levels</c>.</summary>
public sealed class ListLevelsHandler : RevitToolHandler<ListLevelsRequest, Page<LevelInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ListLevelsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListLevelsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListLevelsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListLevelsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<LevelInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageLevelInfo;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<LevelInfo> Execute(ToolCall<ListLevelsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document doc = toolCall.Document.Document;

        List<Level> levels = LevelReader.ReadSorted(doc);
        double projectBaseZ = LevelReader.GetProjectBaseZ(doc);
        return Paginator.Paginate(levels, window, level => new LevelInfo(
            RevitElements.ToRef(level),
            _text.Create(level.Name, DataClass.Technical),
            LevelReader.ToProjectElevationMetres(level, projectBaseZ),
            level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY)?.AsInteger() == 1));
    }
}
