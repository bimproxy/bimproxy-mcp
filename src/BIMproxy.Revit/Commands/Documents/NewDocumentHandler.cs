// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Handler for <c>new_document</c> (toolset documents, risk Write)</summary>
public sealed class NewDocumentHandler : SessionToolHandler<NewDocumentRequest, WriteResult<NewDocumentResult>>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public NewDocumentHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DocumentLifecycleTools.NewDocument;

    /// <inheritdoc />
    protected override JsonTypeInfo<NewDocumentRequest> RequestTypeInfo => ContractsJsonContext.Default.NewDocumentRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<NewDocumentResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultNewDocumentResult;

    /// <inheritdoc />
    internal override WriteResult<NewDocumentResult> Execute(SessionCall<NewDocumentRequest> call)
    {
        NewDocumentRequest request = call.Request;
        UIApplication app = call.Application;
        AllowedFolders folders = DocumentFileSupport.Folders(Services);
        (string template, bool isDefault) = ResolveTemplate(request, app, folders, call);

        string fileName = DocumentSessionRules.NormalizeModelFileName(request.FileName);
        string root = folders.Resolve(request.Folder, null, requireWrite: true, call.Egress);
        string directory = folders.Resolve(request.Folder, request.Subfolder, requireWrite: true, call.Egress);
        if (!Directory.Exists(root))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The folder does not exist on disk.", "Check the folder in the BIMproxy settings.");
        }

        string relativeTarget = string.IsNullOrWhiteSpace(request.Subfolder) ? fileName : request.Subfolder!.Trim().TrimEnd('/', '\\') + "/" + fileName;
        string target = folders.Resolve(request.Folder, relativeTarget, requireWrite: true, call.Egress);
        if (Directory.Exists(target))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A folder has that name.", "Choose another file name.");
        }

        if (File.Exists(target) || DocumentFileSupport.IsFileOpen(app, target))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A file or an open document of that name exists: new_document never replaces one.",
                "Choose another 'fileName'.");
        }

        string relativePath = folders.ToRelative(target)?.RelativePath ?? fileName;
        ModelText folderAlias = _text.Create(folders.Find(request.Folder, call.Egress).Alias, DataClass.Technical);
        ModelText pathText = _text.Create(relativePath, DataClass.Technical);
        string title = Path.GetFileNameWithoutExtension(target);
        const string Summary = "Create a project from the template, save it as a new file and open it.";
        if (request.DryRun)
        {
            return DocumentFileSupport.Result(
                new NewDocumentResult(false, null, _text.Create(title, DataClass.FilePath, Aliases.File), folderAlias, pathText, isDefault),
                true,
                Summary);
        }

        call.CancellationToken.ThrowIfCancellationRequested();
        _ = Directory.CreateDirectory(directory);
        UIDocument opened;
        using var dialogWatch = new CallDialogWatch(app, Services.Dialogs?.BeginCall(call.CallId, Descriptor.Name, null));
        try
        {
            Document created = app.Application.NewProjectDocument(template);
            try
            {
                created.SaveAs(target, new SaveAsOptions { OverwriteExistingFile = false });
            }
            finally
            {
                _ = created.Close(false);
            }

            opened = app.OpenAndActivateDocument(target);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not create the project: " + DocumentFileSupport.HidePaths(ex.Message, target, template),
                "Check that the template is a valid project template for this Revit version, then ask the user.");
        }

        if (dialogWatch.DialogShown)
        {
            call.Warn("dialog_shown", "Revit showed a dialog while creating the project; it was left for the user.");
        }

        Document document = opened.Document;
        return DocumentFileSupport.Result(
            new NewDocumentResult(true, DocumentResolver.GetId(document), _text.Create(document.Title, DataClass.FilePath, Aliases.File), folderAlias, pathText, isDefault),
            false,
            Summary);
    }

    private static (string Path, bool IsDefault) ResolveTemplate(NewDocumentRequest request, UIApplication app, AllowedFolders folders, SessionCall<NewDocumentRequest> call)
    {
        bool hasFolder = !string.IsNullOrWhiteSpace(request.TemplateFolder);
        bool hasPath = !string.IsNullOrWhiteSpace(request.TemplatePath);
        if (hasFolder != hasPath)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'templateFolder' and 'templatePath' go together.",
                "Pass both, or neither to use Revit's default project template.");
        }

        if (!hasFolder)
        {
            string fallback = app.Application.DefaultProjectTemplate;
            if (string.IsNullOrWhiteSpace(fallback) || !File.Exists(fallback))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit has no default project template on this machine.",
                    "Pass 'templateFolder' and 'templatePath' of a .rte file in an allowed folder.");
            }

            return (fallback, true);
        }

        string full = folders.Resolve(request.TemplateFolder, request.TemplatePath, requireWrite: false, call.Egress);
        DocumentSessionRules.EnsureTemplateFileExtension(Path.GetExtension(full));
        if (!File.Exists(full))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The template path does not point to an existing file in this folder.",
                "Check the folder alias and the relative path of the .rte file.");
        }

        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The template path is a link: BIMproxy does not follow links.", "Use the real file below the folder.");
        }

        return (full, false);
    }
}
