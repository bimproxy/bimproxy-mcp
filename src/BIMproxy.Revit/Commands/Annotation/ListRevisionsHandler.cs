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
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>list_revisions</c> (annotation, Read): the revisions of the project with the sheets that list them.</summary>
public sealed class ListRevisionsHandler : RevitToolHandler<ListRevisionsRequest, Page<RevisionInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListRevisionsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RevisionTools.ListRevisions;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListRevisionsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListRevisionsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<RevisionInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageRevisionInfo;

    /// <inheritdoc />
    protected override Page<RevisionInfo> Execute(ToolCall<ListRevisionsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;

        // Revision.GetAllRevisionIds: since Revit 2015 (ordered by sequence number).
        List<Revision> revisions = Revision.GetAllRevisionIds(document).Select(id => document.GetElement(id)).OfType<Revision>().ToList();

        // ViewSheet.GetAllRevisionIds: since Revit 2015 (assigned revisions and revisions with a cloud on the sheet).
        var sheetsByRevision = new Dictionary<long, List<long>>();
        foreach (ViewSheet sheet in ViewReader.ReadSheets(document).OrderBy(s => RevitElements.ToInt64(s.Id)))
        {
            foreach (ElementId revisionId in sheet.GetAllRevisionIds())
            {
                long key = RevitElements.ToInt64(revisionId);
                if (!sheetsByRevision.TryGetValue(key, out List<long>? list))
                {
                    list = [];
                    sheetsByRevision[key] = list;
                }

                list.Add(RevitElements.ToInt64(sheet.Id));
            }
        }

        return Paginator.Paginate(revisions, window, revision => new RevisionInfo(
            RevitElements.ToRef(revision),
            revision.SequenceNumber,
            _text.Create(NumberOf(revision), DataClass.Technical),
            _text.Create(revision.RevisionDate, DataClass.FreeText),
            _text.Create(revision.Description, DataClass.FreeText),
            revision.Issued,
            _text.Create(revision.IssuedBy, DataClass.Person),
            _text.Create(revision.IssuedTo, DataClass.Person),
            sheetsByRevision.TryGetValue(RevitElements.ToInt64(revision.Id), out List<long>? sheets) ? sheets : []));
    }

    private static string NumberOf(Revision revision)
    {
        try
        {
            return revision.RevisionNumber ?? string.Empty;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revisions are numbered per sheet: there is no project-wide number.
            return string.Empty;
        }
    }
}
