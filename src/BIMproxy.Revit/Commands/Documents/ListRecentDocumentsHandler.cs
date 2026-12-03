// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>
/// Handler for <c>list_recent_documents</c> (read): Revit's own recent files list is not available to add-ins, so this lists the
/// documents BIMproxy worked on, from its audit journal. Titles only, never paths.
/// </summary>
public sealed class ListRecentDocumentsHandler : SessionToolHandler<ListRecentDocumentsRequest, Page<RecentDocumentInfo>>
{
    private const int JournalWindow = 5000;

    private readonly IAuditJournal _journal;
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly IAliasTableProvider _aliases;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="journal">Audit journal.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="aliases">Per-project alias tables: the journal stores the alias of a title, never the title.</param>
    public ListRecentDocumentsHandler(ToolHandlerServices services, IAuditJournal journal, Paginator paginator, ModelTextFactory text, IAliasTableProvider aliases)
        : base(services)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _aliases = aliases ?? throw new ArgumentNullException(nameof(aliases));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DocumentFileTools.ListRecentDocuments;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListRecentDocumentsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListRecentDocumentsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<RecentDocumentInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageRecentDocumentInfo;

    /// <inheritdoc />
    internal override Page<RecentDocumentInfo> Execute(SessionCall<ListRecentDocumentsRequest> call)
    {
        PageWindow window = _paginator.GetWindow(new WindowRequest { Limit = call.Request.Limit, Cursor = call.Request.Cursor });
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (Document document in call.Application.Application.Documents)
        {
            if (!document.IsLinked)
            {
                _ = open.Add(DocumentResolver.GetId(document));
            }
        }

        // The journal is newest first: the first entry seen of a document is its last use.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var recent = new List<(string Id, string Title, DateTimeOffset At)>();
        foreach (AuditRecord record in _journal.GetRecent(JournalWindow))
        {
            AuditEntry entry = record.Entry;
            if (string.IsNullOrEmpty(entry.DocumentId) || string.IsNullOrEmpty(entry.DocumentTitle) || !seen.Add(entry.DocumentId!))
            {
                continue;
            }

            // The journal holds the alias of the title (FILE_n); entries written by older versions hold the title itself.
            string title = entry.DocumentTitle!;
            if (Aliases.AliasPattern.IsMatch(title) && Aliases.AliasPattern.Match(title).Length == title.Length)
            {
                if (entry.ProjectKey is null || !_aliases.GetTable(entry.ProjectKey).TryResolve(title, out string real))
                {
                    continue;
                }

                title = real;
            }

            recent.Add((entry.DocumentId!, title, entry.Timestamp));
        }

        return Paginator.Paginate(recent, window, item => new RecentDocumentInfo(
            _text.Create(item.Title, DataClass.FilePath, Aliases.File),
            DocumentFileSupport.FormatUtc(item.At.UtcDateTime),
            open.Contains(item.Id),
            item.Id));
    }

    /// <summary>Carrier of the paging arguments, so that the shared paginator validates them.</summary>
    private sealed record WindowRequest : PagedDocumentRequest;
}
