// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary><c>get_element</c>: reads basic identity and metadata for 1 to 200 Revit elements by id or uniqueId.</summary>
public sealed class GetElementHandler : RevitToolHandler<GetElementRequest, GetElementResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public GetElementHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetElementTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetElementRequest> RequestTypeInfo => ContractsJsonContext.Default.GetElementRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetElementResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetElementResult;

    /// <inheritdoc />
    protected override GetElementResult Execute(ToolCall<GetElementRequest> toolCall)
    {
        GetElementRequest request = toolCall.Request;
        bool hasIds = request.Ids is not null;
        bool hasUniqueIds = request.UniqueIds is not null;
        if (hasIds == hasUniqueIds)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Provide either 'ids' or 'uniqueIds', not both and not neither.",
                "Pass 1 to 200 element ids in 'ids' or 1 to 200 unique ids in 'uniqueIds'.");
        }

        LinkedModel? link = LinkedModel.ResolveOptional(toolCall.Document.Document, request.LinkInstanceId);
        Document doc = link?.Document ?? toolCall.Document.Document;
        long? linkInstanceId = link?.InstanceId;
        var elements = new List<ElementInfo>();
        var notFound = new List<string>();
        var types = new Dictionary<string, QueryTypeInfo>();
        var levels = new Dictionary<string, QueryLevelInfo>();
        Dictionary<string, ElementWorksetInfo>? worksets = doc.IsWorkshared ? new Dictionary<string, ElementWorksetInfo>() : null;

        if (request.Ids is { } ids)
        {
            ValidateBatchSize(ids.Count, "ids");
            foreach (long id in ids)
            {
                toolCall.CancellationToken.ThrowIfCancellationRequested();
                Element? element = id > 0 ? doc.GetElement(new ElementId(id)) : null;
                if (element is null)
                {
                    notFound.Add(id.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    elements.Add(ToElementInfo(doc, element, types, levels, worksets, linkInstanceId));
                }
            }
        }
        else if (request.UniqueIds is { } uniqueIds)
        {
            ValidateBatchSize(uniqueIds.Count, "uniqueIds");
            for (int i = 0; i < uniqueIds.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(uniqueIds[i]))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "'uniqueIds' cannot contain empty values.",
                        "Provide valid Revit UniqueId strings in 'uniqueIds'.");
                }
            }

            foreach (string uniqueId in uniqueIds)
            {
                toolCall.CancellationToken.ThrowIfCancellationRequested();
                Element? element = doc.GetElement(uniqueId);
                if (element is null)
                {
                    notFound.Add(uniqueId);
                }
                else
                {
                    elements.Add(ToElementInfo(doc, element, types, levels, worksets, linkInstanceId));
                }
            }
        }

        // The ids of a link are not ids of the host: highlighting them would select other elements.
        if (link is null)
        {
            toolCall.RecordLiveViewHighlight(LiveViewSelector.SelectForRead(
                Descriptor.Name,
                elements.ConvertAll(static e => e.Element)));
        }

        return new GetElementResult(elements, notFound, types, levels, worksets);
    }

    private ElementInfo ToElementInfo(
        Document doc,
        Element element,
        Dictionary<string, QueryTypeInfo> types,
        Dictionary<string, QueryLevelInfo> levels,
        Dictionary<string, ElementWorksetInfo>? worksets,
        long? linkInstanceId)
    {
        CategoryRef? category = element.Category is { } cat
            ? CategoryCatalog.ToRef(cat, _text)
            : null;

        ElementId typeId = element.GetTypeId();
        Element? typeElement = typeId is not null && typeId != ElementId.InvalidElementId
            ? doc.GetElement(typeId)
            : null;

        long? typeKey = null;
        if (typeElement is not null)
        {
            typeKey = RevitElements.ToInt64(typeElement.Id);
            string typeKeyText = typeKey.Value.ToString(CultureInfo.InvariantCulture);
            if (!types.ContainsKey(typeKeyText))
            {
                string? familyName = (typeElement as ElementType)?.FamilyName;
                types[typeKeyText] = new QueryTypeInfo(
                    _text.Create(typeElement.Name, DataClass.Technical),
                    string.IsNullOrEmpty(familyName) ? null : _text.Create(familyName, DataClass.Technical));
            }
        }

        long? levelKey = null;
        if (ResolveLevel(doc, element) is { } levelElement)
        {
            levelKey = RevitElements.ToInt64(levelElement.Id);
            string levelKeyText = levelKey.Value.ToString(CultureInfo.InvariantCulture);
            if (!levels.ContainsKey(levelKeyText))
            {
                levels[levelKeyText] = new QueryLevelInfo(_text.Create(levelElement.Name, DataClass.Technical));
            }
        }

        return new ElementInfo(
            RevitElements.ToRef(element),
            category,
            // A room, area or space name is user free text (ADR 0016); every other name stays technical.
            _text.Create(element.Name, ElementNameClass.For(category?.BuiltIn)),
            typeKey,
            levelKey,
            element is ElementType,
            worksets is null ? null : ReadWorkset(doc, element, worksets),
            worksets is null ? null : ReadWorksharing(doc, element),
            linkInstanceId);
    }

    private int? ReadWorkset(Document doc, Element element, Dictionary<string, ElementWorksetInfo> worksets)
    {
        WorksetId id = element.WorksetId;
        if (id == WorksetId.InvalidWorksetId)
        {
            return null;
        }

        string key = id.IntegerValue.ToString(CultureInfo.InvariantCulture);
        if (!worksets.ContainsKey(key) && doc.GetWorksetTable().GetWorkset(id) is { } workset)
        {
            worksets[key] = new ElementWorksetInfo(_text.Create(workset.Name, DataClass.Technical));
        }

        return id.IntegerValue;
    }

    private ElementWorksharing ReadWorksharing(Document doc, Element element)
    {
        ElementEditStatus status = WorksharingCheck.Read(doc, element.Id);
        return new ElementWorksharing(
            ElementOwnership.CheckoutName(status.Ownership),
            status.Owner is null ? null : _text.Create(status.Owner, DataClass.Person),
            ElementOwnership.CentralName(status.Update));
    }

    private static Level? ResolveLevel(Document doc, Element element)
    {
        ElementId levelId = element.LevelId;
        if (levelId is not null && levelId != ElementId.InvalidElementId && doc.GetElement(levelId) is Level level)
        {
            return level;
        }

        if (element is View { GenLevel: { } genLevel })
        {
            return genLevel;
        }

        return null;
    }

    private static void ValidateBatchSize(int count, string fieldName)
    {
        if (count < 1 || count > GetElementTool.MaxBatchSize)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'{0}' must contain between 1 and {1} items.", fieldName, GetElementTool.MaxBatchSize),
                "Pass between 1 and 200 items per call and split larger lists across multiple calls.");
        }
    }
}
