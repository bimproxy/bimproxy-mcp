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
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Handler for <c>save_document</c> (toolset documents, risk Write, destructive hint)</summary>
public sealed class SaveDocumentHandler : RevitToolHandler<SaveDocumentRequest, WriteResult<SaveDocumentResult>>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public SaveDocumentHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DocumentFileTools.SaveDocument;

    /// <inheritdoc />
    protected override JsonTypeInfo<SaveDocumentRequest> RequestTypeInfo => ContractsJsonContext.Default.SaveDocumentRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SaveDocumentResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSaveDocumentResult;

    /// <inheritdoc />
    protected override WriteResult<SaveDocumentResult> Execute(ToolCall<SaveDocumentRequest> toolCall)
    {
        SaveDocumentRequest request = toolCall.Request;
        Document document = toolCall.Document.Document;
        if (document.IsLinked)
        {
            throw new BimproxyException(ErrorCodes.DocumentReadOnly, "A linked Revit document cannot be saved.", "Target the host document instead.");
        }

        var facts = new DocumentSaveFacts(
            document.IsModelInCloud,
            document.IsReadOnly,
            !string.IsNullOrEmpty(document.PathName),
            document.IsWorkshared,
            document.IsDetached,
            PathIsCentralModel(document));

        return (request.Mode ?? SaveModes.Save) switch
        {
            SaveModes.Save => Save(toolCall, document, facts),
            SaveModes.SaveAs => SaveAs(toolCall, document, facts, enableWorksharing: false),
            SaveModes.EnableWorksharing => SaveAs(toolCall, document, facts, enableWorksharing: true),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown mode.", "Use 'save', 'save_as' or 'enable_worksharing'."),
        };
    }

    private WriteResult<SaveDocumentResult> Save(ToolCall<SaveDocumentRequest> toolCall, Document document, DocumentSaveFacts facts)
    {
        SaveDocumentRequest request = toolCall.Request;
        DocumentSessionRules.EnsureCanSave(facts);
        string id = toolCall.Document.Id;
        if (!document.IsModified)
        {
            toolCall.Warn("nothing_to_save", "The document has no unsaved changes: the file was not written.");
            return DocumentFileSupport.Result(
                new SaveDocumentResult(SaveModes.Save, false, id, null, null, null, false),
                request.DryRun,
                "Nothing to save: no unsaved changes.");
        }

        bool upgrades = IsSavedByOlderRevit(document.PathName);
        string summary = upgrades
            ? "Save the document to its file. The file was saved by an older Revit: it is upgraded to this Revit version and the older Revit can no longer open it."
            : "Save the document to its file.";
        if (upgrades)
        {
            toolCall.Warn("file_upgraded", "The file on disk was saved by an older Revit: saving upgrades it to this Revit version; the older Revit can no longer open it.");
        }

        if (request.DryRun)
        {
            return DocumentFileSupport.Result(new SaveDocumentResult(SaveModes.Save, false, id, null, null, null, false), true, summary);
        }

        toolCall.SetApprovalDecision(DocumentFileSupport.RequireConfirmation(Services, Descriptor, toolCall.CallId, request.Confirm, summary));
        using var dialogWatch = new CallDialogWatch(toolCall.Application, Services.Dialogs?.BeginCall(toolCall.CallId, toolCall.ToolName, toolCall.Egress));
        try
        {
            // Revit 2027+
            document.Save();
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not save the document: " + DocumentFileSupport.HidePaths(ex.Message, document.PathName),
                "Check that the file is not locked and that the disk has room, then ask the user.");
        }

        long? size = SizeOf(document.PathName);
        if (dialogWatch.DialogShown)
        {
            toolCall.Warn("dialog_shown", "Revit showed a dialog while saving; it was left for the user.");
        }

        return DocumentFileSupport.Result(new SaveDocumentResult(SaveModes.Save, true, DocumentResolver.GetId(document), null, null, size, false), false, summary);
    }

    private WriteResult<SaveDocumentResult> SaveAs(ToolCall<SaveDocumentRequest> toolCall, Document document, DocumentSaveFacts facts, bool enableWorksharing)
    {
        SaveDocumentRequest request = AliasRehydrator.Rehydrate(toolCall.Request, RequestTypeInfo, toolCall.Egress);
        string mode = enableWorksharing ? SaveModes.EnableWorksharing : SaveModes.SaveAs;
        string gridsWorkset = "Shared Levels and Grids";
        string userWorkset = "Workset1";
        if (enableWorksharing)
        {
            CentralModelRules.EnsureEnableWorksharingAllowed(Services.Settings.Current.CentralActionsEnabled);
            DocumentSessionRules.EnsureCanEnableWorksharing(facts, document.CanEnableWorksharing());
            gridsWorkset = request.GridsWorksetName is null ? gridsWorkset : WorksetRules.CheckName(request.GridsWorksetName);
            userWorkset = request.WorksetName is null ? userWorkset : WorksetRules.CheckName(request.WorksetName);
            if (string.Equals(gridsWorkset, userWorkset, StringComparison.OrdinalIgnoreCase))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The two worksets need different names.", "Change 'gridsWorksetName' or 'worksetName'.");
            }
        }
        else
        {
            if (request.GridsWorksetName is not null || request.WorksetName is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'gridsWorksetName' and 'worksetName' only apply to enable_worksharing.", "Remove them.");
            }

            DocumentSessionRules.EnsureCanSaveAs(facts);
        }

        if (string.IsNullOrWhiteSpace(request.Folder))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'folder' is required for save_as and enable_worksharing.",
                "Pass the alias of a folder the user allowed with writing (see list_export_settings), a 'fileName' and optionally a 'subfolder'.");
        }

        string fileName = document.IsFamilyDocument
            ? DocumentSessionRules.NormalizeFamilyFileName(request.FileName)
            : DocumentSessionRules.NormalizeModelFileName(request.FileName);
        AllowedFolders folders = DocumentFileSupport.Folders(Services);
        string root = folders.Resolve(request.Folder, null, requireWrite: true, toolCall.Egress);
        string directory = folders.Resolve(request.Folder, request.Subfolder, requireWrite: true, toolCall.Egress);
        if (!Directory.Exists(root))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The folder does not exist on disk.",
                "Check the folder in the BIMproxy settings.");
        }

        string relativeTarget = string.IsNullOrWhiteSpace(request.Subfolder) ? fileName : request.Subfolder!.Trim().TrimEnd('/', '\\') + "/" + fileName;
        string target = folders.Resolve(request.Folder, relativeTarget, requireWrite: true, toolCall.Egress);
        if (DocumentFileSupport.SamePath(target, document.PathName))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The target is the file of this document.",
                "Use mode 'save' to save the document to its own file, or choose another file name.");
        }

        if (DocumentFileSupport.IsFileOpen(toolCall.Application, target))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A document with that file name is open in Revit: it cannot be replaced.",
                "Choose another file name.");
        }

        bool exists = File.Exists(target);
        if (Directory.Exists(target))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A folder has that name.", "Choose another file name.");
        }

        if (exists && request.Overwrite != true)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A file of that name already exists in the folder: nothing was written.",
                "Choose another 'fileName', or pass 'overwrite': true (it also needs the user's confirmation) to replace it.");
        }

        AllowedPath? relative = folders.ToRelative(target);
        string relativePath = relative?.RelativePath ?? fileName;
        string summary = enableWorksharing
            ? "Enable worksharing and save the model as the central model under a new name. This cannot be undone; the open document moves to the new file."
            : "Save the document under a new name; the open document moves to the new file.";
        if (request.DryRun)
        {
            return DocumentFileSupport.Result(
                new SaveDocumentResult(mode, false, toolCall.Document.Id, _text.Create(folders.Find(request.Folder, toolCall.Egress).Alias, DataClass.Technical), _text.Create(relativePath, DataClass.Technical), null, exists),
                true,
                summary);
        }

        string fullSummary = exists ? summary + " It replaces an existing file." : summary;
        if (enableWorksharing)
        {
            // Permanent: only a click in the BIMproxy window issues the grant; the AI's 'confirm' is never looked at.
            if (Services.Approvals?.TryConsumeGrant(toolCall.CallId, Descriptor.Name) != true)
            {
                throw DocumentFileSupport.HumanApprovalRequired(fullSummary, Descriptor.Name, "Enabling worksharing changes the file for good and BIMproxy cannot undo it.");
            }

            toolCall.SetApprovalDecision("approved-revit");
        }
        else
        {
            toolCall.SetApprovalDecision(DocumentFileSupport.RequireConfirmation(Services, Descriptor, toolCall.CallId, request.Confirm, fullSummary));
        }

        _ = Directory.CreateDirectory(directory);
        using var dialogWatch = new CallDialogWatch(toolCall.Application, Services.Dialogs?.BeginCall(toolCall.CallId, toolCall.ToolName, toolCall.Egress));
        var saveOptions = new SaveAsOptions { OverwriteExistingFile = exists };
        try
        {
            if (enableWorksharing)
            {
                document.EnableWorksharing(gridsWorkset, userWorkset);
                saveOptions.SetWorksharingOptions(new WorksharingSaveAsOptions { SaveAsCentral = true });
                toolCall.Warn("worksharing_enabled", "Worksharing is now enabled on the open document; this cannot be undone.");
            }

            document.SaveAs(target, saveOptions);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                (enableWorksharing && document.IsWorkshared ? "Worksharing was enabled but " : string.Empty) + "Revit could not save the document under the new name: " + DocumentFileSupport.HidePaths(ex.Message, target, document.PathName),
                "Check that the folder is writable and the disk has room, then ask the user." + (enableWorksharing ? " Worksharing stays enabled on the open document until it is closed without saving." : string.Empty));
        }

        if (dialogWatch.DialogShown)
        {
            toolCall.Warn("dialog_shown", "Revit showed a dialog while saving; it was left for the user.");
        }

        toolCall.Warn(
            "document_moved",
            "The open document now points to the new file and its documentId changed with the path: use the returned documentId from now on. Undo records and modelVersion tokens of earlier calls on the old documentId no longer apply.");
        return DocumentFileSupport.Result(
            new SaveDocumentResult(mode, true, DocumentResolver.GetId(document), _text.Create(folders.Find(request.Folder, toolCall.Egress).Alias, DataClass.Technical), _text.Create(relativePath, DataClass.Technical), SizeOf(target), exists),
            false,
            summary);
    }

    /// <inheritdoc />
    protected override ResolvedDocument ResolveAfterExecute(UIApplication app, ResolvedDocument document)
    {
        // Save as changes the path and title, so the documentId.
        string current = DocumentResolver.GetId(document.Document);
        return string.Equals(current, document.Id, StringComparison.Ordinal) ? document : Services.Documents.Resolve(app, current);
    }

    private static bool PathIsCentralModel(Document document)
    {
        if (!document.IsDetached || string.IsNullOrEmpty(document.PathName))
        {
            return false;
        }

        try
        {
            using ModelPath? central = document.GetWorksharingCentralModelPath();
            return central is not null
                && DocumentFileSupport.SamePath(ModelPathUtils.ConvertModelPathToUserVisiblePath(central), document.PathName);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            return false;
        }
    }

    private static bool IsSavedByOlderRevit(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            using BasicFileInfo info = BasicFileInfo.Extract(path);
            return !info.IsSavedInCurrentVersion && !info.IsSavedInLaterVersion;
        }
        catch (Exception ex) when (RevitRefusal.Is(ex) || ex is IOException)
        {
            return false;
        }
    }

    private static long? SizeOf(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
