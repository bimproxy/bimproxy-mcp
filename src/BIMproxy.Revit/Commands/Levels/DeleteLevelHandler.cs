// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Levels;

/// <summary><c>delete_level</c> (core, Destructive)</summary>
public sealed class DeleteLevelHandler : RevitWriteHandler<DeleteLevelRequest, DeleteLevelResult>
{
    /// <summary>Initializes a new instance.</summary>
    public DeleteLevelHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DeleteLevelTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<DeleteLevelRequest> RequestTypeInfo => ContractsJsonContext.Default.DeleteLevelRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<DeleteLevelResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultDeleteLevelResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<DeleteLevelRequest> context)
    {
        Document document = context.Document.Document;
        Level level = ModifyLevelHandler.ResolveLevel(document, context.Request.Id);

        using var collector = new FilteredElementCollector(document);
        if (collector.OfClass(typeof(Level)).GetElementCount() <= 1)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Cannot delete the only remaining level in the document.",
                "Create another level first before deleting this level.");
        }

        DeletionImpact impact = InspectImpact(document, level);
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            "Delete 1 level (total {0} element(s): 1 level, {1} view(s), {2} hosted element(s)).",
            impact.TotalCount,
            impact.ViewsCount,
            impact.HostedElementsCount);

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 0,
            DeleteCount: impact.TotalCount,
            DeletedKinds: impact.Kinds,
            Summary: summary,

            // DeletedKinds carries Level, which always needs a human (WritePolicy). It is not flagged always-confirm, so that
            // deleting a level and everything that goes with it, all created by this session, runs freely.
            OwnDeleteCount: context.CountOwn(impact.Ids.Select(static id => RevitElements.ToInt64(id))));
    }

    /// <inheritdoc />
    protected override DeleteLevelResult Apply(WriteContext<DeleteLevelRequest> context)
    {
        Document document = context.Document.Document;
        Level level = ModifyLevelHandler.ResolveLevel(document, context.Request.Id);
        ElementRef levelRef = RevitElements.ToRef(level);
        DeletionImpact impact = InspectImpact(document, level);

        ICollection<ElementId> deletedIds = context.Transaction("BIMproxy: delete level", () =>
        {
            try
            {
                return document.Delete(level.Id);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to delete this level.",
                    "A level cannot be deleted while its associated view is active or if it is the last level in the document. Switch active view and retry.",
                    ex);
            }
        });

        return new DeleteLevelResult(levelRef, deletedIds.Count, impact.ViewsCount, impact.HostedElementsCount);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<DeleteLevelRequest> context, WriteChangeSnapshot changes) =>
        context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun)
            : UndoAvailability.Unavailable(UndoUnavailableReasons.ContainsDeletions);

    private static DeletionImpact InspectImpact(Document document, Level level)
    {
        var impacted = new HashSet<ElementId> { level.Id };

        IList<ElementId> dependents = level.GetDependentElements(null);
        foreach (ElementId depId in dependents)
        {
            if (depId is not null && depId != ElementId.InvalidElementId)
            {
                _ = impacted.Add(depId);
            }
        }

        DeletedElementKinds kinds = DeletedElementKinds.Level;
        int viewsCount = 0;
        int hostedElementsCount = 0;

        foreach (ElementId id in impacted)
        {
            if (id == level.Id)
            {
                continue;
            }

            Element? element = document.GetElement(id);
            if (element is null)
            {
                continue;
            }

            kinds |= ClassifySensitiveKind(element);
            if (element is View)
            {
                viewsCount++;
            }
            else if (element.LevelId == level.Id || element.Category is { CategoryType: CategoryType.Model })
            {
                hostedElementsCount++;
            }
        }

        return new DeletionImpact(impacted.Count, viewsCount, hostedElementsCount, kinds, impacted);
    }

    private static DeletedElementKinds ClassifySensitiveKind(Element element) => element switch
    {
        ViewSheet => DeletedElementKinds.Sheet,
        View => DeletedElementKinds.View,
        Level => DeletedElementKinds.Level,
        Family => DeletedElementKinds.Family,
        _ => DeletedElementKinds.None,
    };

    private readonly struct DeletionImpact
    {
        public DeletionImpact(int totalCount, int viewsCount, int hostedElementsCount, DeletedElementKinds kinds, IReadOnlyCollection<ElementId> ids)
        {
            TotalCount = totalCount;
            ViewsCount = viewsCount;
            HostedElementsCount = hostedElementsCount;
            Kinds = kinds;
            Ids = ids;
        }

        public IReadOnlyCollection<ElementId> Ids { get; }

        public int TotalCount { get; }

        public int ViewsCount { get; }

        public int HostedElementsCount { get; }

        public DeletedElementKinds Kinds { get; }
    }
}
