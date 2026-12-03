// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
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
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>
/// Handler for <c>preview_change_impact</c> (analysis, Read): tries a delete, a type change or a move for real, collects what Revit
/// deletes, alters and complains about, and ALWAYS rolls it back.
/// <para>
/// Guarantee: the change runs inside a <c>TransactionGroup</c> that is never committed or assimilated (rolled back in a
/// <c>finally</c>), so it never reaches the undo stack of Revit nor the BIMproxy undo store; the call holds a write tracking scope of
/// <see cref="ModelVersionTracker"/> that is never committed, so the <c>DocumentChanged</c> events of the attempt are dropped and the
/// model version token does not move; a failures preprocessor collects warnings and errors, so Revit shows no dialog (a dialog that
/// still appears fails the call after the rollback).
/// </para>
/// </summary>
public sealed class PreviewChangeImpactHandler : RevitToolHandler<PreviewChangeImpactRequest, PreviewChangeImpactResult>
{
    private const string TransactionName = "BIMproxy: preview change impact";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public PreviewChangeImpactHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RelationshipTools.PreviewChangeImpact;

    /// <inheritdoc />
    protected override JsonTypeInfo<PreviewChangeImpactRequest> RequestTypeInfo => ContractsJsonContext.Default.PreviewChangeImpactRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<PreviewChangeImpactResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePreviewChangeImpactResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override PreviewChangeImpactResult Execute(ToolCall<PreviewChangeImpactRequest> toolCall)
    {
        PreviewChangeImpactRequest request = toolCall.Request;
        Document document = toolCall.Document.Document;
        RelationshipRules.ValidateImpactArguments(request.Operation, request.TypeId, request.Vector);
        IReadOnlyList<long> ids = RelationshipRules.ValidateIds(request.Ids, RelationshipLimits.MaxImpactElements);
        if (document.IsLinked)
        {
            throw new BimproxyException(ErrorCodes.DocumentReadOnly, "A linked Revit document cannot be tried.", "Target the host document instead.");
        }

        if (document.IsModifiable)
        {
            throw new BimproxyException(ErrorCodes.RevitBusy, "Revit is running a command on this document.", "Finish the current Revit command, then retry.");
        }

        if (RevitDocumentState.GetActiveEditModeName(document) is { } editMode)
        {
            throw new BimproxyException(
                ErrorCodes.RevitEditMode,
                "Revit is in an edit mode on this document.",
                "Finish or cancel the current edit mode in Revit, then retry.",
                ErrorDetails.Technical(("editMode", editMode)));
        }

        List<Element> elements = Resolve(document, ids, request.Operation);
        RequireOwnership(document, elements);
        ElementType? newType = null;
        XYZ? vector = null;
        if (request.Operation == ImpactOperations.ChangeType)
        {
            newType = (document.GetElement(new ElementId(request.TypeId!.Value)) as ElementType)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a type of this model.", "Call list_types for the category of the elements.");
            Element? unsuitable = elements.FirstOrDefault(e => !e.IsValidType(newType.Id));
            if (unsuitable is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The new type does not suit one of the elements.",
                    "Pass a type of the same category and family kind (list_types), or split 'ids' by category.",
                    ErrorDetails.Technical(("id", RevitElements.ToInt64(unsuitable.Id).ToString(CultureInfo.InvariantCulture))));
            }
        }
        else if (request.Operation == ImpactOperations.Move)
        {
            IReadOnlyList<double> v = request.Vector!;
            vector = AnalysisSupport.ProjectToInternal(document).OfVector(
                new XYZ(AnalysisSupport.Feet(v[0]), AnalysisSupport.Feet(v[1]), v.Count == 3 ? AnalysisSupport.Feet(v[2]) : 0));
        }

        var requested = new HashSet<long>(ids);
        Attempt attempt = Try(toolCall, document, request.Operation, elements, newType, vector);
        toolCall.CancellationToken.ThrowIfCancellationRequested();

        // The elements exist again (rolled back): read their categories now.
        List<long> deletedIds = attempt.Deleted.Where(id => !attempt.Added.Contains(id)).OrderBy(id => id).ToList();
        List<long> modifiedIds = attempt.Modified.Where(id => !attempt.Deleted.Contains(id) && !attempt.Added.Contains(id)).OrderBy(id => id).ToList();
        bool truncated = deletedIds.Count > RelationshipLimits.MaxImpactListed || modifiedIds.Count > RelationshipLimits.MaxImpactListed;
        var counts = new Dictionary<(long? Id, string Name), int>();
        var deleted = new List<ImpactedElement>();
        foreach (long id in deletedIds)
        {
            Element? element = document.GetElement(new ElementId(id));
            string categoryName = element?.Category?.Name ?? "(no category)";
            long? categoryId = element?.Category is { } category ? RevitElements.ToInt64(category.Id) : null;
            counts[(categoryId, categoryName)] = counts.TryGetValue((categoryId, categoryName), out int count) ? count + 1 : 1;
            if (element is not null && deleted.Count < RelationshipLimits.MaxImpactListed)
            {
                deleted.Add(Impacted(element, requested));
            }
        }

        var modified = new List<ImpactedElement>();
        foreach (long id in modifiedIds)
        {
            if (modified.Count >= RelationshipLimits.MaxImpactListed)
            {
                break;
            }

            if (document.GetElement(new ElementId(id)) is { } element)
            {
                modified.Add(Impacted(element, requested));
            }
        }

        IReadOnlyList<CountEntry> byCategory = AnalysisRules.TopCounts(counts, int.MaxValue)
            .Select(r => new CountEntry(r.Id, _text.Create(r.Name, DataClass.Technical), r.Count))
            .ToList();
        return new PreviewChangeImpactResult(
            request.Operation,
            attempt.Refusal is null && !attempt.Blocked,
            attempt.Refusal is null ? null : _text.Create(attempt.Refusal, DataClass.FreeText),
            ids.Count,
            deletedIds.Count,
            deleted,
            byCategory,
            modifiedIds.Count,
            modified,
            attempt.Added.Count,
            attempt.Failures.Select(f => new ImpactFailure(f.Severity, _text.Create(f.Description, DataClass.FreeText), f.ElementIds)).ToList(),
            truncated,
            RolledBack: true);
    }

    /// <summary>
    /// In a workshared model Revit refuses (or asks to borrow) an edit of an element that the user does not own, and a read tool
    /// must never take ownership: the preview is refused unless every requested element, and every element that depends on one of
    /// them (hosted elements, tags, dimensions...), is already owned by the current user. The dependents are the ones a delete
    /// or a type change would also touch, so Revit would borrow them during the attempt, and a rollback does not give them back.
    /// </summary>
    private static void RequireOwnership(Document document, IReadOnlyList<Element> elements)
    {
        if (!document.IsWorkshared)
        {
            return;
        }

        foreach (Element element in elements)
        {
            RequireOwned(document, element.Id);

            // Element.GetDependentElements(ElementFilter): since Revit 2018.1; a null filter returns every logical child.
            foreach (ElementId dependent in element.GetDependentElements(null))
            {
                RequireOwned(document, dependent);
            }
        }
    }

    private static void RequireOwned(Document document, ElementId id)
    {
        // WorksharingUtils.GetCheckoutStatus(Document, ElementId): since Revit 2012. It never changes ownership.
        if (WorksharingUtils.GetCheckoutStatus(document, id) != CheckoutStatus.OwnedByCurrentUser)
        {
            throw new BimproxyException(
                ErrorCodes.DocumentReadOnly,
                "In a workshared model the preview needs elements that you own: one of 'ids', or an element that depends on one of them, is not owned by you.",
                "Borrow the elements in Revit (or use assign_worksets / the Revit editing tools), then retry; BIMproxy never takes ownership in a read tool.",
                ErrorDetails.Technical(("id", RevitElements.ToInt64(id).ToString(CultureInfo.InvariantCulture))));
        }
    }

    private static List<Element> Resolve(Document document, IReadOnlyList<long> ids, string operation)
    {
        var elements = new List<Element>(ids.Count);
        foreach (long id in ids)
        {
            Element? element = document.GetElement(new ElementId(id));
            bool unsuitable = element is null || (operation != ImpactOperations.Delete && (element is ElementType || element is View));
            if (element is null || unsuitable)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    operation == ImpactOperations.Delete
                        ? "One of 'ids' is not an element of this document."
                        : "One of 'ids' is not a model or annotation element of this document.",
                    "Pass instance ids from query_elements; only a delete preview accepts types and views.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            elements.Add(element);
        }

        return elements;
    }

    private ImpactedElement Impacted(Element element, HashSet<long> requested) => new(
        RevitElements.ToRef(element),
        element.Category is { } category ? _text.Create(category.Name, DataClass.Technical) : null,
        requested.Contains(RevitElements.ToInt64(element.Id)));

    private Attempt Try(
        ToolCall<PreviewChangeImpactRequest> toolCall,
        Document document,
        string operation,
        List<Element> elements,
        ElementType? newType,
        XYZ? vector)
    {
        if (operation == ImpactOperations.Move && elements.FirstOrDefault(e => e.Pinned) is { } pinned)
        {
            // Element.Pinned: since Revit 2015. Revit refuses to move a pinned element: no need to try.
            return new Attempt(
                new HashSet<long>(),
                new HashSet<long>(),
                new HashSet<long>(),
                Array.Empty<RevitFailureRecord>(),
                false,
                "Element " + RevitElements.ToInt64(pinned.Id).ToString(CultureInfo.InvariantCulture) + " is pinned: unpin it first.");
        }

        string documentId = toolCall.Document.Id;
        var added = new HashSet<long>();
        var modified = new HashSet<long>();
        var deleted = new HashSet<long>();
        var collector = new ImpactFailureCollector();
        string? refusal = null;
        List<ElementId> elementIds = elements.Select(e => e.Id).ToList();

        void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
        {
            if (e.GetDocument() is not { } changed || DocumentResolver.GetId(changed) != documentId || e.Operation != Autodesk.Revit.DB.Events.UndoOperation.TransactionCommitted)
            {
                return;
            }

            foreach (ElementId id in e.GetAddedElementIds())
            {
                _ = added.Add(RevitElements.ToInt64(id));
            }

            foreach (ElementId id in e.GetModifiedElementIds())
            {
                _ = modified.Add(RevitElements.ToInt64(id));
            }

            foreach (ElementId id in e.GetDeletedElementIds())
            {
                _ = deleted.Add(RevitElements.ToInt64(id));
            }
        }

        using var dialogWatch = new CallDialogWatch(toolCall.Application);

        // A write tracking scope that is never committed: ModelVersionTracker drops the DocumentChanged events of the attempt.
        using WriteTrackingScope tracking = Services.Versions.BeginWriteScope(toolCall.Document.Id);
        toolCall.Application.Application.DocumentChanged += OnDocumentChanged;
        try
        {
            using var group = new TransactionGroup(document, TransactionName);
            if (group.Start() != TransactionStatus.Started)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to start a transaction group.",
                    "Check that the document is editable and no command is active in Revit, then retry.");
            }

            try
            {
                using var transaction = new Transaction(document, TransactionName);
                if (transaction.Start() != TransactionStatus.Started)
                {
                    throw new BimproxyException(ErrorCodes.RevitFailure, "Revit refused to start a transaction.", "Check that the document is editable, then retry.");
                }

                collector.AttachTo(transaction);
                try
                {
                    switch (operation)
                    {
                        case ImpactOperations.Delete:
                            // Document.Delete(ICollection<ElementId>): since Revit 2011; returns the deleted elements and everything that depended on them.
                            foreach (ElementId id in document.Delete(elementIds))
                            {
                                _ = deleted.Add(RevitElements.ToInt64(id));
                            }

                            break;
                        case ImpactOperations.ChangeType:
                            foreach (ElementId id in elementIds)
                            {
                                // The element is read again here: an earlier change type may have replaced or invalidated the first object.
                                if (document.GetElement(id) is { } element && element.GetTypeId() != newType!.Id)
                                {
                                    // Element.ChangeTypeId: since Revit 2011.
                                    _ = element.ChangeTypeId(newType.Id);
                                }
                            }

                            break;
                        default:
                            // ElementTransformUtils.MoveElements: since Revit 2012.
                            ElementTransformUtils.MoveElements(document, elementIds, vector!);
                            break;
                    }

                    // The commit runs the failure processing: warnings are collected and deleted, errors stop the change.
                    if (transaction.Commit() != TransactionStatus.Committed && !collector.Blocked)
                    {
                        refusal = "Revit did not accept the change.";
                    }
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    refusal = RevitMessage.Of(ex);
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    refusal = RevitMessage.Of(ex);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    refusal = RevitMessage.Of(ex);
                }
            }
            finally
            {
                if (group.GetStatus() == TransactionStatus.Started)
                {
                    // Never Commit or Assimilate: the model goes back to its state before the call.
                    _ = group.RollBack();
                }
            }
        }
        finally
        {
            toolCall.Application.Application.DocumentChanged -= OnDocumentChanged;
        }

        dialogWatch.ThrowIfDialogShown();
        return new Attempt(added, modified, deleted, collector.Failures, collector.Blocked, refusal);
    }

    private sealed record Attempt(
        HashSet<long> Added,
        HashSet<long> Modified,
        HashSet<long> Deleted,
        IReadOnlyList<RevitFailureRecord> Failures,
        bool Blocked,
        string? Refusal);
}
