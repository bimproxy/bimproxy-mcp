// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary>Handler for <c>list_materials</c> (materials, Read).</summary>
public sealed class ListMaterialsHandler : RevitToolHandler<ListMaterialsRequest, Page<MaterialInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListMaterialsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MaterialTools.ListMaterials;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListMaterialsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListMaterialsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<MaterialInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageMaterialInfo;

    /// <inheritdoc />
    protected override Page<MaterialInfo> Execute(ToolCall<ListMaterialsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;

        // An alias written by the AI in the name filter stands for the real text of this project.
        ListMaterialsRequest request = AliasRehydrator.Rehydrate(toolCall.Request, RequestTypeInfo, toolCall.Egress);

        using FilteredElementCollector? source = request.Ids is null ? new FilteredElementCollector(document) : null;
        IEnumerable<Material> materials;
        if (request.Ids is { } ids)
        {
            if (ids.Count is 0 or > 500)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold 1 to 500 material ids.", "Pass ids from list_materials, or omit 'ids' to list every material.");
            }

            materials = ids.Distinct().Select(id => MaterialSupport.Require(document, id, "ids")).ToList();
        }
        else
        {
            materials = source!.OfClass(typeof(Material)).Cast<Material>();
        }

        List<Material> ordered = materials
            .Where(m => NameMatches(m.Name, request.NameContains))
            .Where(m => string.IsNullOrEmpty(request.Class) || string.Equals(m.MaterialClass, request.Class, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => RevitElements.ToInt64(m.Id))
            .ToList();

        // The asset values cost a full read of the assets: only on request, and the usage counts are computed once.
        MaterialAssetReader? assets = request.IncludeAssets == true
            ? new MaterialAssetReader(document, _text, new AllowedFolders(Services.Settings.Current.EffectiveFiles))
            : null;
        return Paginator.Paginate(ordered, window, m => MaterialSupport.ToInfo(document, m, _text, assets));
    }

    private static bool NameMatches(string name, string? filter)
    {
        if (string.IsNullOrEmpty(filter))
        {
            return true;
        }

        if (name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return true;
    }
}
