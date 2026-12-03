// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// <c>delete_elements</c> (core, Destructive): deletes 1 to 500 elements and their cascading dependents,
/// counting exact dependent impact and sensitive kinds in <c>Plan</c> before policy evaluation.
/// </summary>
public sealed class DeleteElementsHandler : RevitWriteHandler<DeleteElementsRequest, DeleteElementsResult>
{
    /// <summary>Human-readable reason reported in <see cref="UndoAvailability.Reason"/> for deletions.</summary>
    public const string DeletionsUndoReason = "deletions are restored with Ctrl+Z in Revit";

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public DeleteElementsHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DeleteElementsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<DeleteElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.DeleteElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<DeleteElementsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultDeleteElementsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<DeleteElementsRequest> context)
    {
        List<long> requestedIds = ValidateRequestedIds(context.Request.Ids);
        Document document = context.Document.Document;

        var missing = new List<long>();
        var impacted = new HashSet<ElementId>();
        var requestedElements = new List<Element>(requestedIds.Count);

        foreach (long idValue in requestedIds)
        {
            var elementId = new ElementId(idValue);
            Element? element = document.GetElement(elementId);
            if (element is null)
            {
                missing.Add(idValue);
                continue;
            }

            requestedElements.Add(element);
            _ = impacted.Add(elementId);
        }

        if (missing.Count > 0)
        {
            string missingText = string.Join(", ", missing.Select(static id => id.ToString(CultureInfo.InvariantCulture)));
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One or more requested elements were not found in the document.",
                "Verify element ids with query_elements or get_element before calling delete_elements.",
                ErrorDetails.Technical(("missingIds", missingText)));
        }

        foreach (Element element in requestedElements)
        {
            // Element.GetDependentElements(null): since Revit 2018.1 — lists elements that Revit deletes with this host/parent.
            IList<ElementId> dependents = element.GetDependentElements(null);
            foreach (ElementId depId in dependents)
            {
                if (depId is not null && depId != ElementId.InvalidElementId)
                {
                    _ = impacted.Add(depId);
                }
            }
        }

        DeletedElementKinds kinds = DeletedElementKinds.None;
        foreach (ElementId id in impacted)
        {
            Element? element = document.GetElement(id);
            if (element is null)
            {
                continue;
            }

            kinds |= ClassifySensitiveKind(element);
        }

        int totalCount = impacted.Count;
        int dependentCount = Math.Max(0, totalCount - requestedIds.Count);
        bool alwaysConfirm = (kinds & DeletedElementKinds.Level) != 0;
        string summary = dependentCount > 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                "Delete {0} element(s) ({1} requested, {2} dependent).",
                totalCount,
                requestedIds.Count,
                dependentCount)
            : string.Format(
                CultureInfo.InvariantCulture,
                "Delete {0} element(s).",
                totalCount);

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 0,
            DeleteCount: totalCount,
            DeletedKinds: kinds,
            Summary: summary,
            AlwaysConfirm: alwaysConfirm);
    }

    /// <inheritdoc />
    protected override DeleteElementsResult Apply(WriteContext<DeleteElementsRequest> context)
    {
        List<long> requestedIds = ValidateRequestedIds(context.Request.Ids);
        Document document = context.Document.Document;
        var deletedIds = new HashSet<long>();

        context.RunInChunks(requestedIds, "BIMproxy: delete elements", chunk =>
        {
            var remainingIds = new List<ElementId>(chunk.Count);
            foreach (long id in chunk)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var elementId = new ElementId(id);
                // Skip elements already cascade-deleted when their host/parent was deleted in an earlier chunk.
                if (document.GetElement(elementId) is not null)
                {
                    remainingIds.Add(elementId);
                }
            }

            if (remainingIds.Count == 0)
            {
                return;
            }

            ICollection<ElementId> chunkDeleted;
            try
            {
                chunkDeleted = document.Delete(remainingIds);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to delete one or more of the requested elements.",
                    "Some elements cannot be deleted (for example system types, active views, or locked elements). Check the ids and retry.",
                    ex);
            }

            foreach (ElementId deletedId in chunkDeleted)
            {
                _ = deletedIds.Add(RevitElements.ToInt64(deletedId));
            }
        });

        return new DeleteElementsResult(requestedIds, deletedIds.Count);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<DeleteElementsRequest> context, WriteChangeSnapshot changes) =>
        context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun)
            : UndoAvailability.Unavailable(DeletionsUndoReason);

    private static List<long> ValidateRequestedIds(IReadOnlyList<long>? ids)
    {
        if (ids is null || ids.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' must contain at least 1 element id.",
                "Pass 1 to 500 element ids in 'ids'.");
        }

        if (ids.Count > DeleteElementsTool.MaxIds)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'ids' accepts at most {0} element ids per call.", DeleteElementsTool.MaxIds),
                "Split the deletion into calls of at most 500 ids.");
        }

        var unique = new List<long>(ids.Count);
        var seen = new HashSet<long>();
        foreach (long id in ids)
        {
            if (id <= 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Every element id in 'ids' must be a positive 64-bit integer.",
                    "Pass valid ElementId values returned by read tools.");
            }

            if (seen.Add(id))
            {
                unique.Add(id);
            }
        }

        return unique;
    }

    private static DeletedElementKinds ClassifySensitiveKind(Element element) => element switch
    {
        ViewSheet => DeletedElementKinds.Sheet,
        View => DeletedElementKinds.View,
        Level => DeletedElementKinds.Level,
        Family => DeletedElementKinds.Family,
        _ => DeletedElementKinds.None,
    };
}
