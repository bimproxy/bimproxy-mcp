// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Revit.Commands.Coordination;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>
/// <c>get_document_info</c>: kind, saved version, worksharing flags, project length unit, coordinates summary
/// and the session state used before saving: where the file lives (a class,
/// never a path), worksharing role, whether it can be saved, last write time, active view, editable worksets.
/// Project Information values are deliberately not read here.
/// </summary>
public sealed class GetDocumentInfoHandler : RevitToolHandler<GetDocumentInfoRequest, DocumentInfoResult>
{
    // Positions are measured from the internal origin: this is what the survey point and base point report.
    private static readonly UnitsInfo MetresInternal = new("m", "internal");

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public GetDocumentInfoHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetDocumentInfoTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetDocumentInfoRequest> RequestTypeInfo => ContractsJsonContext.Default.GetDocumentInfoRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<DocumentInfoResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseDocumentInfoResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => MetresInternal;

    /// <inheritdoc />
    protected override DocumentInfoResult Execute(ToolCall<GetDocumentInfoRequest> toolCall)
    {
        Document doc = toolCall.Document.Document;

        // Document.IsModelInCloud: since Revit 2019.1. Document.GetWorksharingCentralModelPath: since 2013.
        var facts = new DocumentSaveFacts(doc.IsModelInCloud, doc.IsReadOnly, !string.IsNullOrEmpty(doc.PathName), doc.IsWorkshared, doc.IsDetached);
        string pathClass = DocumentSessionRules.ClassifyPath(doc.PathName, facts.IsCloud);
        string? role = DocumentSessionRules.GetWorksharingRole(doc.IsWorkshared, doc.IsDetached, doc.IsWorkshared && !doc.IsDetached && IsCentralFile(doc));

        // Document.ActiveView: old API. It is null for a document that has no active window.
        View? activeView = doc.ActiveView;
        bool withhold = !doc.IsFamilyDocument && CoordinationSupport.Withholds(toolCall.Egress.Level);
        if (withhold)
        {
            CoordinationSupport.WarnWithheld(toolCall.Warn);
        }

        return new DocumentInfoResult(
            DocumentFacts.GetKind(doc),
            DocumentFacts.GetSavedInRevitVersion(doc),
            doc.IsWorkshared,
            doc.IsDetached,
            doc.IsReadOnly,
            doc.IsModified,
            DocumentFacts.GetLengthUnit(doc),
            doc.IsFamilyDocument ? null : DocumentFacts.GetCoordinates(doc, withhold),
            pathClass,
            role,
            !doc.IsFamilyDocument && DocumentSessionRules.CanSave(facts),
            pathClass == DocumentPathClasses.Disk ? LastWrite(doc.PathName) : null,
            activeView is null ? null : RevitElements.ToInt64(activeView.Id),
            activeView is null ? null : _text.Create(activeView.Name, DataClass.Technical),
            doc.IsWorkshared ? CountEditableWorksets(doc) : null);
    }

    private static bool IsCentralFile(Document document)
    {
        try
        {
            using ModelPath central = document.GetWorksharingCentralModelPath();
            string visible = ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
            return string.Equals(visible, document.PathName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return false;
        }
    }

    private static string? LastWrite(string path)
    {
        try
        {
            return File.Exists(path) ? DocumentFileSupport.FormatUtc(File.GetLastWriteTimeUtc(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int CountEditableWorksets(Document document) =>
        new FilteredWorksetCollector(document)
            .OfKind(WorksetKind.UserWorkset)
            .Cast<Workset>()
            .Count(w => w.IsEditable);
}
