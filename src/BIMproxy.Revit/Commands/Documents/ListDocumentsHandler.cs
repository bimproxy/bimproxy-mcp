// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>
/// <c>list_documents</c>. Does not derive from <see cref="RevitToolHandler{TRequest, TData}"/>: it must work when no
/// document is open and when the active document is a family, and it targets no single document.
/// </summary>
public sealed class ListDocumentsHandler : IRevitToolHandler
{
    private readonly ToolHandlerServices _services;
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListDocumentsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
    {
        _services = services;
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor => ListDocumentsTool.Descriptor;

    /// <inheritdoc />
    public ToolOutcome Execute(
        UIApplication app,
        JsonElement arguments,
        string callId,
        CancellationToken cancellationToken,
        Action<int, int>? reportProgress = null,
        string? mcpSessionId = null)
    {
        ListDocumentsRequest request = Parse(arguments);
        PageWindow window = _paginator.GetWindow(new WindowRequest { Limit = request.Limit, Cursor = request.Cursor });
        cancellationToken.ThrowIfCancellationRequested();

        Document? active = app.ActiveUIDocument?.Document;

        // Application.Documents is the only enumeration of open documents; linked documents are part of it.
        List<Document> documents = app.Application.Documents
            .Cast<Document>()
            .Where(document => request.IncludeLinked || !document.IsLinked)
            .Select(document => (Document: document, Id: DocumentResolver.GetId(document)))
            .OrderBy(entry => entry.Document.Title, StringComparer.Ordinal)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .Select(entry => entry.Document)
            .ToList();

        Page<DocumentSummary> page = Paginator.Paginate(documents, window, document => new DocumentSummary(
            DocumentResolver.GetId(document),
            _text.Create(document.Title, DataClass.FilePath, Aliases.File),
            document.IsFamilyDocument ? DocumentKindNames.Family : DocumentKindNames.Project,
            active is not null && document.Equals(active),
            document.IsWorkshared,
            document.IsReadOnly,
            document.IsModified,
            document.IsLinked));

        // The envelope document is the active one (absent when nothing is open): it lets the server notice a change of active document.
        ResolvedDocument? resolved = active is null ? null : _services.Documents.Resolve(app, null);
        DocumentRef? activeReference = resolved?.Reference;
        if (resolved is not null)
        {
            _services.Harvester.EnsureHarvested(resolved);
        }

        // Titles of every open document go through the active project's alias table (FILE_n stays stable for it).
        string? projectKey = active is null ? null : SensitiveValueHarvester.ProjectKeyOf(active);
        EgressFilter egress = _services.Egress.ForProject(projectKey);
        IReadOnlyCollection<string> revealed = _services.Reveals?.ConsumeForNextResponse(mcpSessionId, projectKey)
            ?? Array.Empty<string>();
        EgressFilter responseEgress = egress.WithRevealedAliases(revealed);
        var response = new ToolResponse<Page<DocumentSummary>>(
            page,
            activeReference,
            ModelVersion: null,
            Units: null,
            Descriptor.UntrustedFields,
            []);
        return new ToolOutcome(responseEgress.Success(response, ContractsJsonContext.Default.ToolResponsePageDocumentSummary), activeReference, responseEgress.LevelName, projectKey);
    }

    private ListDocumentsRequest Parse(JsonElement arguments)
    {
        try
        {
            return arguments.Deserialize(ContractsJsonContext.Default.ListDocumentsRequest)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "Arguments must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Arguments do not match the tool input schema (unknown property, wrong type or invalid value).",
                "Check the input schema of '" + Descriptor.Name + "' and retry with valid arguments.",
                ErrorDetails.Technical(("path", ex.Path ?? "$")));
        }
    }

    /// <summary>Carrier of the paging arguments, so that the shared paginator validates them.</summary>
    private sealed record WindowRequest : PagedDocumentRequest;
}
