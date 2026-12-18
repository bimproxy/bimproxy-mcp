// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>reload_keynotes</c> (annotation, Write): reads the keynote file again.</summary>
public sealed class ReloadKeynotesHandler : RevitWriteHandler<ReloadKeynotesRequest, ReloadKeynotesResult>
{
    /// <summary>Initializes a new instance.</summary>
    public ReloadKeynotesHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RevisionTools.ReloadKeynotes;

    /// <inheritdoc />
    protected override JsonTypeInfo<ReloadKeynotesRequest> RequestTypeInfo => ContractsJsonContext.Default.ReloadKeynotesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ReloadKeynotesResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultReloadKeynotesResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ReloadKeynotesRequest> context) =>
        new(0, 1, 0, DeletedElementKinds.None, "Reload the keynote table from its file.");

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ReloadKeynotesRequest> context, WriteChangeSnapshot changes) =>
        UndoAvailability.Unavailable(context.IsDryRun ? UndoUnavailableReasons.DryRun : "a reloaded keynote table is restored with Ctrl+Z in Revit");

    /// <inheritdoc />
    protected override ReloadKeynotesResult Apply(WriteContext<ReloadKeynotesRequest> context)
    {
        KeynoteTable table = KeynoteTable.GetKeynoteTable(context.Document.Document);
        if (context.IsDryRun)
        {
            return new ReloadKeynotesResult("dry_run", table.GetKeyBasedTreeEntries().Count());
        }

        ExternalResourceLoadStatus status = ExternalResourceLoadStatus.Uninitialized;
        context.Transaction("BIMproxy: reload keynotes", () =>
        {
            try
            {
                status = table.Reload(null);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw Failed(ex);
            }
        });

        if (status is not (ExternalResourceLoadStatus.Success or ExternalResourceLoadStatus.ResourceAlreadyCurrent))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not reload the keynote table (" + status + ").",
                "Check the keynote file in Manage > Additional Settings > Keynoting: it must exist and be readable. Nothing was changed.");
        }

        return new ReloadKeynotesResult(
            status == ExternalResourceLoadStatus.Success ? "reloaded" : "already_current",
            table.GetKeyBasedTreeEntries().Count());
    }

    private static BimproxyException Failed(System.Exception ex) =>
        new(
            ErrorCodes.RevitFailure,
            "Revit could not reload the keynote table.",
            "The project may have no keynote file: set one in Manage > Additional Settings > Keynoting. Nothing was changed.",
            ex);
}
