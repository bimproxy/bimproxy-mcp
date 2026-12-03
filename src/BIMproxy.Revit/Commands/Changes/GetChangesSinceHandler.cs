// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Changes;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Changes;

/// <summary><c>get_changes_since</c>: returns merged element changes since a previous model version token.</summary>
public sealed class GetChangesSinceHandler : RevitToolHandler<GetChangesSinceRequest, ChangesSinceResult>
{
    private readonly ModelVersionTracker _versions;
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public GetChangesSinceHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        _versions = services.Versions;
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetChangesSinceTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetChangesSinceRequest> RequestTypeInfo => ContractsJsonContext.Default.GetChangesSinceRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ChangesSinceResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseChangesSinceResult;

    /// <inheritdoc />
    protected override ChangesSinceResult Execute(ToolCall<GetChangesSinceRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);

        if (!ModelVersionToken.TryParse(toolCall.Request.ModelVersion, out ModelVersionToken fromToken))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'modelVersion' is not a valid model version token.",
                "Pass the exact 'modelVersion' returned by a previous tool response.");
        }

        if (!string.Equals(fromToken.DocumentId, toolCall.Document.Id, StringComparison.Ordinal))
        {
            throw new BimproxyException(
                ErrorCodes.DocumentNotFound,
                "The 'modelVersion' token belongs to a different document than the target document.",
                "Pass the matching 'documentId' (the prefix before the first '.' in 'modelVersion'), or read the current document again.");
        }

        if (!_versions.TryGetChangesSince(toolCall.Document, fromToken, out MergedChanges merged, out ModelVersionToken toToken))
        {
            throw new BimproxyException(
                ErrorCodes.ChangesUnavailable,
                "Change history is not available for the supplied 'modelVersion' token.",
                "Read the model again; the change history does not go back that far.");
        }

        var ordered = new List<ChangedItem>(merged.Added.Count + merged.Modified.Count + merged.Deleted.Count);
        foreach (long id in merged.Added)
        {
            ordered.Add(new ChangedItem(id, ElementChangeKind.Added));
        }

        foreach (long id in merged.Modified)
        {
            ordered.Add(new ChangedItem(id, ElementChangeKind.Modified));
        }

        foreach (long id in merged.Deleted)
        {
            ordered.Add(new ChangedItem(id, ElementChangeKind.Deleted));
        }

        Page<ChangedItem> page = Paginator.Paginate(ordered, window, static item => item);

        Document doc = toolCall.Document.Document;
        var added = new List<ElementRef>();
        var modified = new List<ElementRef>();
        var deleted = new List<DeletedElement>();
        bool movedToDeleted = false;

        foreach (ChangedItem item in page.Items)
        {
            switch (item.Kind)
            {
                case ElementChangeKind.Added:
                    Element? addedElement = doc.GetElement(new ElementId(item.Id));
                    if (addedElement is not null)
                    {
                        added.Add(RevitElements.ToRef(addedElement));
                    }
                    else
                    {
                        deleted.Add(new DeletedElement(item.Id));
                        movedToDeleted = true;
                    }

                    break;

                case ElementChangeKind.Modified:
                    Element? modifiedElement = doc.GetElement(new ElementId(item.Id));
                    if (modifiedElement is not null)
                    {
                        modified.Add(RevitElements.ToRef(modifiedElement));
                    }
                    else
                    {
                        deleted.Add(new DeletedElement(item.Id));
                        movedToDeleted = true;
                    }

                    break;

                case ElementChangeKind.Deleted:
                    deleted.Add(new DeletedElement(item.Id));
                    break;
            }
        }

        if (movedToDeleted && deleted.Count > 1)
        {
            deleted.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        }

        var transactionNames = new List<BIMproxy.Contracts.Model.ModelText>(merged.TransactionNames.Count);
        foreach (string name in merged.TransactionNames)
        {
            transactionNames.Add(_text.Create(name, DataClass.Technical));
        }

        return new ChangesSinceResult(
            added,
            modified,
            deleted,
            transactionNames,
            fromToken.ToString(),
            toToken.ToString(),
            page.TotalCount,
            page.NextCursor);
    }

    private readonly record struct ChangedItem(long Id, ElementChangeKind Kind);
}
