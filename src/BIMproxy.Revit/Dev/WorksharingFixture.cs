// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Worksharing fixture (<c>worksharing</c>): central and local files below a folder named <c>bimproxy-worksharing</c>.</summary>
internal static class WorksharingFixture
{
    /// <summary>Folder name every file of the worksharing fixture must sit below.</summary>
    private const string WorksharingFixtureFolder = "bimproxy-worksharing";

    /// <summary>The only code that checks out, synchronizes or creates worksharing files.</summary>
    public static DevWorksharingResult Handle(UIApplication app, DevWorksharingParams request)
    {
        // No failure dialog may block an unattended run: warnings are deleted, errors roll the operation back.
        app.Application.FailuresProcessing += RollBackFailures;
        try
        {
            return HandleCore(app, request);
        }
        finally
        {
            app.Application.FailuresProcessing -= RollBackFailures;
        }
    }

    private static void RollBackFailures(object? sender, Autodesk.Revit.DB.Events.FailuresProcessingEventArgs e)
    {
        FailuresAccessor? failures = e.GetFailuresAccessor();
        if (failures is null)
        {
            return;
        }

        failures.DeleteAllWarnings();
        if (failures.GetSeverity() >= FailureSeverity.Error)
        {
            e.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack);
        }
    }

    private static DevWorksharingResult HandleCore(UIApplication app, DevWorksharingParams request)
    {
        Document? document = app.ActiveUIDocument?.Document;
        switch (request.Action)
        {
            case "info":
                return new DevWorksharingResult(
                    app.Application.Username,
                    document?.IsWorkshared ?? false,
                    WorksharingCheck.StatusReads,
                    document?.PathName,
                    null);

            case "enableCentral":
                {
                    if (document is null || document.IsWorkshared || string.IsNullOrWhiteSpace(request.Path))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'enableCentral' needs an open, not yet workshared document and 'path'.");
                    }

                    RequireFixtureFolder(request.Path!);
                    document.EnableWorksharing("Shared Levels and Grids", "Workset1");
                    var options = new SaveAsOptions { OverwriteExistingFile = true };
                    var worksharing = new WorksharingSaveAsOptions { SaveAsCentral = true };
                    options.SetWorksharingOptions(worksharing);
                    document.SaveAs(request.Path!, options);
                    return new DevWorksharingResult(app.Application.Username, document.IsWorkshared, WorksharingCheck.StatusReads, document.PathName, null);
                }

            case "createLocal":
                {
                    if (string.IsNullOrWhiteSpace(request.CentralPath) || string.IsNullOrWhiteSpace(request.Path))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'createLocal' needs 'centralPath' and 'path'.");
                    }

                    RequireFixtureFolder(request.CentralPath!);
                    RequireFixtureFolder(request.Path!);
                    ModelPath central = ModelPathUtils.ConvertUserVisiblePathToModelPath(request.CentralPath!);
                    ModelPath local = ModelPathUtils.ConvertUserVisiblePathToModelPath(request.Path!);
                    WorksharingUtils.CreateNewLocal(central, local);
                    return new DevWorksharingResult(app.Application.Username, false, WorksharingCheck.StatusReads, request.Path, null);
                }

            case "openLocal":
                {
                    if (string.IsNullOrWhiteSpace(request.Path))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'openLocal' needs 'path'.");
                    }

                    RequireFixtureFolder(request.Path!);
                    if (!string.IsNullOrWhiteSpace(request.ParkPath) && document is not null)
                    {
                        // Revit refuses to open a local copy while its central model is open
                        // (CannotOpenBothCentralAndLocalException), and the active document cannot be closed: park on an
                        // unrelated fixture file, close the previous document, then open the local.
                        RequireFixtureFolder(request.ParkPath!);
                        Document previous = document;
                        _ = app.OpenAndActivateDocument(request.ParkPath!);
                        previous.Close(false);
                    }

                    var options = new OpenOptions { DetachFromCentralOption = DetachFromCentralOption.DoNotDetach };
                    UIDocument opened = app.OpenAndActivateDocument(ModelPathUtils.ConvertUserVisiblePathToModelPath(request.Path!), options, false);
                    return new DevWorksharingResult(app.Application.Username, opened.Document.IsWorkshared, WorksharingCheck.StatusReads, opened.Document.PathName, null);
                }

            case "checkout":
                {
                    if (document is null || !document.IsWorkshared || request.Ids is not { Length: > 0 } ids)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'checkout' needs a workshared active document and 'ids'.");
                    }

                    RequireFixtureFolder(document.PathName);
                    ICollection<ElementId> got = WorksharingUtils.CheckoutElements(document, ids.Select(static id => new ElementId(id)).ToList());
                    return new DevWorksharingResult(
                        app.Application.Username,
                        true,
                        WorksharingCheck.StatusReads,
                        document.PathName,
                        got.Select(static id => RevitElements.ToInt64(id)).ToArray());
                }

            case "borrowed":
                {
                    // The ids (among 'ids') this session currently has checked out.
                    if (document is null || !document.IsWorkshared || request.Ids is not { Length: > 0 } ids)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'borrowed' needs a workshared active document and 'ids'.");
                    }

                    long[] mine = [.. ids.Where(id => WorksharingUtils.GetCheckoutStatus(document, new ElementId(id)) == CheckoutStatus.OwnedByCurrentUser)];
                    return new DevWorksharingResult(app.Application.Username, true, WorksharingCheck.StatusReads, document.PathName, mine);
                }

            case "synchronize":
                {
                    if (document is null || !document.IsWorkshared)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'synchronize' needs a workshared active document.");
                    }

                    RequireFixtureFolder(document.PathName);

                    // Without relinquishing anything: the elements stay borrowed by the current user.
                    var sync = new SynchronizeWithCentralOptions { SaveLocalBefore = false, SaveLocalAfter = true, Comment = "BIMproxy fixture" };
                    sync.SetRelinquishOptions(new RelinquishOptions(false));
                    document.SynchronizeWithCentral(new TransactWithCentralOptions(), sync);
                    return new DevWorksharingResult(app.Application.Username, true, WorksharingCheck.StatusReads, document.PathName, null);
                }

            case "checkOff":
            case "checkOn":
                WorksharingCheck.Disabled = request.Action == "checkOff";
                return new DevWorksharingResult(app.Application.Username, document?.IsWorkshared ?? false, WorksharingCheck.StatusReads, document?.PathName, null);

            case "save":
                {
                    // Saves the active fixture document, so that stop-revit.ps1 finds no modified document.
                    if (document is null)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'save' needs an active document.");
                    }

                    RequireFixtureFolder(document.PathName);
                    document.Save();
                    return new DevWorksharingResult(app.Application.Username, document.IsWorkshared, WorksharingCheck.StatusReads, document.PathName, null);
                }

            case "release":
                {
                    // Synchronizes and relinquishes everything.
                    if (document is null || !document.IsWorkshared)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'release' needs a workshared active document.");
                    }

                    RequireFixtureFolder(document.PathName);
                    var release = new SynchronizeWithCentralOptions { SaveLocalBefore = false, SaveLocalAfter = true, Comment = "BIMproxy fixture release" };
                    release.SetRelinquishOptions(new RelinquishOptions(true));
                    document.SynchronizeWithCentral(new TransactWithCentralOptions(), release);
                    return new DevWorksharingResult(app.Application.Username, true, WorksharingCheck.StatusReads, document.PathName, null);
                }

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown action; expected 'info', 'enableCentral', 'createLocal', 'openLocal', 'checkout' or 'synchronize'.");
        }
    }

    private static void RequireFixtureFolder(string? path)
    {
        string full = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path);
        string marker = Path.DirectorySeparatorChar + WorksharingFixtureFolder + Path.DirectorySeparatorChar;
        if (!full.Contains(marker, StringComparison.OrdinalIgnoreCase))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The worksharing fixture only touches files in a folder named '" + WorksharingFixtureFolder + "'.");
        }
    }
}

internal sealed record DevWorksharingParams(string? Action = null, string? Path = null, string? CentralPath = null, long[]? Ids = null, string? ParkPath = null);

internal sealed record DevWorksharingResult(string? Username, bool IsWorkshared, long StatusReads, string? Path, long[]? Ids);
#endif
