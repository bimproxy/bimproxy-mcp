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

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>
/// Handler for <c>open_document</c> (toolset documents, risk Write): opens a <c>.rvt</c> from an allowed folder and activates it.
/// It never attaches to a central model (workshared files are opened detached, never as a local copy), never opens a cloud file,
/// refuses files saved by a newer Revit and files already open, and never answers a dialog. The decision rules are those of
/// <see cref="DocumentSessionRules.PlanOpen"/>. It targets no document, so it works with no document open.
/// </summary>
public sealed class OpenDocumentHandler : SessionToolHandler<OpenDocumentRequest, WriteResult<OpenDocumentResult>>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public OpenDocumentHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DocumentFileTools.OpenDocument;

    /// <inheritdoc />
    protected override JsonTypeInfo<OpenDocumentRequest> RequestTypeInfo => ContractsJsonContext.Default.OpenDocumentRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<OpenDocumentResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultOpenDocumentResult;

    /// <inheritdoc />
    internal override WriteResult<OpenDocumentResult> Execute(SessionCall<OpenDocumentRequest> call)
    {
        OpenDocumentRequest request = call.Request;
        UIApplication app = call.Application;
        AllowedFolders folders = DocumentFileSupport.Folders(Services);
        string full = folders.Resolve(request.Folder, request.Path, requireWrite: false, call.Egress);
        if (!File.Exists(full))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The path does not point to an existing file in this folder.",
                "Check the folder alias and the relative path of the .rvt file.");
        }

        // A link to elsewhere is not followed.
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The path is a link: BIMproxy does not follow links.", "Use the real file below the folder.");
        }

        DocumentSessionRules.EnsureProjectFileExtension(Path.GetExtension(full));
        OpenPlan plan;
        string? savedVersion;
        bool workshared;
        try
        {
            // BasicFileInfo.Extract: since Revit 2013 (IsSavedInLaterVersion 2017, Format 2019). It reads the file header only.
            using BasicFileInfo info = BasicFileInfo.Extract(full);
            workshared = info.IsWorkshared;
            savedVersion = string.IsNullOrWhiteSpace(info.Format) ? null : info.Format;
            plan = DocumentSessionRules.PlanOpen(new OpenFileFacts(
                Path.GetExtension(full),
                DocumentFileSupport.IsFileOpen(app, full),
                info.IsSavedInLaterVersion,
                info.IsSavedInCurrentVersion,
                info.IsWorkshared,
                info.IsLocal || info.IsCreatedLocal || info.IsInProgress,
                request.DetachFromCentral));
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot read this file: it is not a valid Revit model, or it is corrupted or locked. " + DocumentFileSupport.HidePaths(ex.Message, full),
                "Check the file with the user.");
        }

        string title = Path.GetFileNameWithoutExtension(full);
        if (plan.UpgradeInMemory)
        {
            call.Warn("upgraded_in_memory", "The file was saved by an older Revit: Revit upgrades it in memory; the file on disk changes only when it is saved.");
        }

        if (request.DryRun)
        {
            return DocumentFileSupport.Result(
                new OpenDocumentResult(false, null, _text.Create(title, DataClass.FilePath, Aliases.File), DocumentKindNames.Project, workshared, plan.Detach, savedVersion, plan.UpgradeInMemory),
                true,
                plan.Detach ? "Open the model detached from its central model." : "Open the model.");
        }

        call.CancellationToken.ThrowIfCancellationRequested();
        var options = new OpenOptions { Audit = false };
        if (plan.Detach)
        {
            // DetachFromCentralOption.DetachAndPreserveWorksets: since Revit 2013.
            options.DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets;
        }

        if (workshared)
        {
            // WorksetConfiguration(WorksetConfigurationOption): since Revit 2014; OpenOptions.SetOpenWorksetsConfiguration: 2014.
            options.SetOpenWorksetsConfiguration(new WorksetConfiguration(request.OpenAllWorksets == true ? WorksetConfigurationOption.OpenAllWorksets : WorksetConfigurationOption.CloseAllWorksets));
        }

        UIDocument opened;
        using var dialogWatch = new CallDialogWatch(app, Services.Dialogs?.BeginCall(call.CallId, Descriptor.Name, null));
        try
        {
            // ModelPathUtils.ConvertUserVisiblePathToModelPath: since Revit 2012; OpenAndActivateDocument(ModelPath, OpenOptions, bool): since 2013.
            // detachAndPrompt is false: Revit never asks the user whether to keep worksets.
            using ModelPath modelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(full);
            opened = app.OpenAndActivateDocument(modelPath, options, false);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not open the file: " + DocumentFileSupport.HidePaths(ex.Message, full),
                "Ask the user to open the file in Revit and look at the message it shows.");
        }

        if (dialogWatch.DialogShown)
        {
            call.Warn("dialog_shown", "Revit showed a dialog while opening; it was left for the user.");
        }

        Document document = opened.Document;
        return DocumentFileSupport.Result(
            new OpenDocumentResult(
                true,
                DocumentResolver.GetId(document),
                _text.Create(document.Title, DataClass.FilePath, Aliases.File),
                document.IsFamilyDocument ? DocumentKindNames.Family : DocumentKindNames.Project,
                document.IsWorkshared,
                document.IsDetached,
                savedVersion,
                plan.UpgradeInMemory),
            false,
            plan.Detach ? "Opened the model detached from its central model." : "Opened the model.");
    }
}
