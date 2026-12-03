// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>clean_annotations</c> (annotation, Destructive): deletes orphan tags and empty text notes.</summary>
public sealed class CleanAnnotationsHandler : RevitWriteHandler<CleanAnnotationsRequest, CleanAnnotationsResult>
{
    private const string OrphanTags = "orphan_tags";
    private const string BlankTags = "blank_tags";
    private const int MaxReportedIds = 200;
    private const string EmptyTextNotes = "empty_text_notes";
    private const string Both = "both";

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public CleanAnnotationsHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnnotationQualityTools.CleanAnnotations;

    /// <inheritdoc />
    protected override JsonTypeInfo<CleanAnnotationsRequest> RequestTypeInfo => ContractsJsonContext.Default.CleanAnnotationsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CleanAnnotationsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCleanAnnotationsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CleanAnnotationsRequest> context)
    {
        (List<ElementId> tags, List<ElementId> notes) = Find(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 0,
            DeleteCount: tags.Count + notes.Count,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Delete {0} orphan tag(s) and {1} empty text note(s).", tags.Count, notes.Count));
    }

    /// <inheritdoc />
    protected override CleanAnnotationsResult Apply(WriteContext<CleanAnnotationsRequest> context)
    {
        Document document = context.Document.Document;
        (List<ElementId> tags, List<ElementId> notes) = Find(document, context.Request);
        List<ElementId> all = tags.Concat(notes).ToList();
        int deleted = 0;

        context.RunInChunks(all, "BIMproxy: clean annotations", chunk =>
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            List<ElementId> existing = chunk.Where(id => document.GetElement(id) is not null).ToList();
            if (existing.Count > 0)
            {
                deleted += document.Delete(existing).Count;
            }
        });

        return new CleanAnnotationsResult(tags.Count, notes.Count, deleted, all.Take(MaxReportedIds).Select(id => RevitElements.ToInt64(id)).ToList());
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<CleanAnnotationsRequest> context, WriteChangeSnapshot changes) =>
        context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun)
            : UndoAvailability.Unavailable(DeleteElementsHandler.DeletionsUndoReason);

    private static (List<ElementId> Tags, List<ElementId> Notes) Find(Document document, CleanAnnotationsRequest request)
    {
        string remove = request.Remove ?? Both;
        if (remove is not (OrphanTags or BlankTags or EmptyTextNotes or Both))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'remove' is not supported.", "Use orphan_tags, blank_tags, empty_text_notes or both.");
        }

        ElementId? viewId = null;
        if (request.ViewId is { } id)
        {
            if (id <= 0 || document.GetElement(new ElementId(id)) is not View { IsTemplate: false } view)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' does not correspond to a view of this document.", "Call list_views to find valid view ids, or omit 'viewId' to clean the whole model.");
            }

            viewId = view.Id;
        }

        var tags = new List<ElementId>();
        if (remove is OrphanTags or BlankTags or Both)
        {
            bool blank = remove == BlankTags;
            tags.AddRange(Collect<IndependentTag>(document, viewId, c => c.OfClass(typeof(IndependentTag))).Where(t => IsOrphan(t) || (blank && IsBlank(t))).Select(t => t.Id));
            tags.AddRange(Collect<RoomTag>(document, viewId, c => c.OfCategory(BuiltInCategory.OST_RoomTags).WhereElementIsNotElementType()).Where(IsOrphan).Select(t => t.Id));
            tags.AddRange(Collect<AreaTag>(document, viewId, c => c.OfCategory(BuiltInCategory.OST_AreaTags).WhereElementIsNotElementType()).Where(t => t.Area is null).Select(t => t.Id));
        }

        var notes = new List<ElementId>();
        if (remove is EmptyTextNotes or Both)
        {
            notes.AddRange(Collect<TextNote>(document, viewId, c => c.OfClass(typeof(TextNote))).Where(n => string.IsNullOrWhiteSpace(n.Text)).Select(n => n.Id));
        }

        return (tags.Distinct().ToList(), notes);
    }

    private static List<T> Collect<T>(Document document, ElementId? viewId, Func<FilteredElementCollector, FilteredElementCollector> filter)
        where T : Element
    {
        using FilteredElementCollector collector = viewId is null ? new FilteredElementCollector(document) : new FilteredElementCollector(document, viewId);
        return filter(collector).OfType<T>().ToList();
    }

    private static bool IsOrphan(IndependentTag tag)
    {
        try
        {
            // IndependentTag.IsOrphaned, GetTaggedElementIds, TagText: since Revit 2022.
            return tag.IsOrphaned || tag.GetTaggedElementIds().Count == 0;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // A tag without tag behavior has nothing to read: it is left alone.
            return false;
        }
    }

    private static bool IsBlank(IndependentTag tag)
    {
        try
        {
            // IndependentTag.TagText: since Revit 2022.
            return string.IsNullOrWhiteSpace(tag.TagText);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsOrphan(RoomTag tag) =>
        tag.Room is null && tag.TaggedRoomId.LinkInstanceId == ElementId.InvalidElementId;
}
