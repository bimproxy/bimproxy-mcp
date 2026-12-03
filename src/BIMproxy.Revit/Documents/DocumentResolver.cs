// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;

namespace BIMproxy.Revit.Documents;

/// <summary>A document resolved for a call.</summary>
/// <param name="Document">The Revit document.</param>
/// <param name="Id">Its opaque id.</param>
/// <param name="Reference">Its reference, returned to the AI.</param>
public sealed record ResolvedDocument(Document Document, string Id, DocumentRef Reference);

/// <summary>Resolves the <c>documentId</c> of a request to an open Revit document. Main thread only.</summary>
public sealed class DocumentResolver
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="text">Model text factory.</param>
    public DocumentResolver(ModelTextFactory text)
    {
        _text = text;
    }

    /// <summary>Computes the id of a document.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The id.</returns>
    public static string GetId(Document document) =>
        DocumentIds.Compute(document.CreationGUID, document.PathName, document.Title);

    /// <summary>Resolves a document.</summary>
    /// <param name="app">Revit application.</param>
    /// <param name="documentId">Requested id; null for the active document.</param>
    /// <returns>The resolved document.</returns>
    /// <exception cref="BimproxyException"><c>no_document</c> or <c>document_not_found</c>.</exception>
    public ResolvedDocument Resolve(UIApplication app, string? documentId)
    {
        Document? active = app.ActiveUIDocument?.Document;
        if (documentId is null)
        {
            if (active is null)
            {
                throw new BimproxyException(ErrorCodes.NoDocument, "No document is open in Revit.", "Ask the user to open a Revit model, then retry.");
            }

            return Create(active, isActive: true);
        }

        foreach (Document document in app.Application.Documents)
        {
            if (!document.IsLinked && string.Equals(GetId(document), documentId, System.StringComparison.Ordinal))
            {
                return Create(document, active is not null && document.Equals(active));
            }
        }

        throw new BimproxyException(ErrorCodes.DocumentNotFound, "No open document has this documentId.", "Omit 'documentId' to use the active document. The document may have been closed.");
    }

    private ResolvedDocument Create(Document document, bool isActive)
    {
        string id = GetId(document);
        return new ResolvedDocument(document, id, new DocumentRef(id, _text.Create(document.Title, DataClass.FilePath, Aliases.File), isActive));
    }
}
