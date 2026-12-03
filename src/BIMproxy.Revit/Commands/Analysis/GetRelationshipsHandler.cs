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
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>Handler for <c>get_relationships</c> (analysis, Read): host, hosted, joined, group, assembly, rooms, level, type and dependents.</summary>
public sealed class GetRelationshipsHandler : RevitToolHandler<GetRelationshipsRequest, Page<ElementRelationships>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public GetRelationshipsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RelationshipTools.GetRelationships;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetRelationshipsRequest> RequestTypeInfo => ContractsJsonContext.Default.GetRelationshipsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<ElementRelationships>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageElementRelationships;

    /// <inheritdoc />
    protected override Page<ElementRelationships> Execute(ToolCall<GetRelationshipsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        IReadOnlyList<long> ids = RelationshipRules.ValidateIds(toolCall.Request.Ids, RelationshipLimits.MaxRelationshipElements);
        var elements = new List<Element>(ids.Count);
        foreach (long id in ids)
        {
            Element element = document.GetElement(new ElementId(id))
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "One of 'ids' is not an element of this document.",
                    "Verify the ids with query_elements.",
                    ErrorDetails.Technical(("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            elements.Add(element);
        }

        elements.Sort((a, b) => RevitElements.ToInt64(a.Id).CompareTo(RevitElements.ToInt64(b.Id)));
        return Paginator.Paginate(elements, window, element =>
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            return Read(document, element);
        });
    }

    private static long? IdOrNull(ElementId? id) =>
        id is null || id == ElementId.InvalidElementId ? null : RevitElements.ToInt64(id);

    private static string? CategoryName(Element? element) =>
        element?.Category is { } category && category.BuiltInCategory != BuiltInCategory.INVALID ? category.BuiltInCategory.ToString() : null;

    private static RelatedElement? Related(Document document, ElementId? id) =>
        id is null || id == ElementId.InvalidElementId ? null : new RelatedElement(RevitElements.ToInt64(id), CategoryName(document.GetElement(id)));

    private static RelatedElement? Related(Element? element) =>
        element is null ? null : new RelatedElement(RevitElements.ToInt64(element.Id), CategoryName(element));

    private static List<long> Sorted(IEnumerable<ElementId> ids, long except)
    {
        var result = new SortedSet<long>();
        foreach (ElementId id in ids)
        {
            long value = RevitElements.ToInt64(id);
            if (value != except)
            {
                _ = result.Add(value);
            }
        }

        return result.ToList();
    }

    private ElementRelationships Read(Document document, Element element)
    {
        long self = RevitElements.ToInt64(element.Id);
        bool truncated = false;
        List<RelatedElement> Cap(List<long> list)
        {
            if (list.Count > RelationshipLimits.MaxRelatedIds)
            {
                truncated = true;
                list = list.GetRange(0, RelationshipLimits.MaxRelatedIds);
            }

            return list.Select(id => new RelatedElement(id, CategoryName(document.GetElement(new ElementId(id))))).ToList();
        }

        // Element.GetDependentElements: since Revit 2018.1 (the elements Revit deletes with this one; a null filter keeps them all).
        List<long> dependents = Sorted(element.GetDependentElements(null), self);

        var hosted = new SortedSet<long>();
        if (element is HostObject host)
        {
            // HostObject.FindInserts: since Revit 2011. Rectangular openings and shadows are not elements worth listing.
            foreach (long id in Sorted(host.FindInserts(false, false, true, true), self))
            {
                _ = hosted.Add(id);
            }
        }

        foreach (long dependentId in dependents)
        {
            // FamilyInstance.Host: since Revit 2011 (face-hosted instances are dependents of the element that owns the face).
            if (document.GetElement(new ElementId(dependentId)) is FamilyInstance { Host: { } instanceHost } && RevitElements.ToInt64(instanceHost.Id) == self)
            {
                _ = hosted.Add(dependentId);
            }
        }

        var instance = element as FamilyInstance;
        List<long> subComponents = instance is null ? new List<long>() : Sorted(instance.GetSubComponentIds(), self);
        return new ElementRelationships(
            RevitElements.ToRef(element),
            element.Category is { } category ? _text.Create(category.Name, DataClass.Technical) : null,
            IdOrNull(element.GetTypeId()),
            IdOrNull(element.LevelId),
            Related(instance?.Host),
            Cap(hosted.ToList()),
            Cap(Joined(document, element)),
            Related(document, element.GroupId),
            Related(document, element.AssemblyInstanceId),
            Related(instance?.SuperComponent),
            Cap(subComponents),
            Related(instance?.Room),
            Related(instance?.Space),
            Related(instance?.FromRoom),
            Related(instance?.ToRoom),
            Cap(dependents),
            dependents.Count,
            truncated);
    }

    private static List<long> Joined(Document document, Element element)
    {
        if (element is ElementType)
        {
            return new List<long>();
        }

        try
        {
            // JoinGeometryUtils.GetJoinedElements: since Revit 2014.
            return Sorted(JoinGeometryUtils.GetJoinedElements(document, element), RevitElements.ToInt64(element.Id));
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // An element that cannot be joined (annotation, family document) has no joined elements.
            return new List<long>();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Same: Revit refuses the query for this kind of element.
            return new List<long>();
        }
    }
}
