// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Leak inventory (<c>canaryInventory</c>): opens, plants and closes a copy below an allowed folder.</summary>
internal sealed class CanaryInventoryDevMethod
{
    private readonly BimproxySettingsStore _settingsStore;
    private readonly IEgressFilterFactory _egressFactory;

    public CanaryInventoryDevMethod(BimproxySettingsStore settingsStore, IEgressFilterFactory egressFactory)
    {
        _settingsStore = settingsStore;
        _egressFactory = egressFactory;
    }

    public CanaryInventoryResult Handle(UIApplication app, CanaryInventoryParams request)
    {
        if (string.Equals(request.Action, "level", StringComparison.Ordinal))
        {
            PrivacyLevel wanted = request.Level?.ToUpperInvariant() switch
            {
                "OPEN" => PrivacyLevel.Open,
                "PROTECTED" => PrivacyLevel.Protected,
                "STRICT" => PrivacyLevel.Strict,
                _ => throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'level' needs open, protected or strict."),
            };
            string previous = _settingsStore.Current.PrivacyLevel.ToString().ToLowerInvariant();
            _ = _settingsStore.RestorePrivacyLevel(wanted);

            // The egress filter factory keeps the level it was built with: the leak inventory (tests only) sets it too.
            if (_egressFactory is EgressFilterFactory)
            {
                System.Reflection.FieldInfo? field = typeof(EgressFilterFactory).GetField("<Level>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (field is null)
                {
                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The egress filter factory has no level field to set.");
                }

                field.SetValue(_egressFactory, wanted);
            }
            return new CanaryInventoryResult(null, [], 0, 0, new Dictionary<string, int>(), false, previous);
        }
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'canaryInventory' requires 'path'.");
        }

        var folders = new AllowedFolders(_settingsStore.Current.EffectiveFiles);
        if (folders.ToRelative(request.Path!) is null)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "canaryInventory refuses a file outside the allowed folders.");
        }

        string fullPath = Path.GetFullPath(request.Path!);
        Document? target = null;
        foreach (Document candidate in app.Application.Documents)
        {
            if (!string.IsNullOrEmpty(candidate.PathName) && string.Equals(Path.GetFullPath(candidate.PathName), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                target = candidate;
                break;
            }
        }

        switch (request.Action)
        {
            case "open":
                {
                    target ??= app.OpenAndActivateDocument(fullPath).Document;
                    return new CanaryInventoryResult(DocumentResolver.GetId(target), [], 0, 0, new Dictionary<string, int>());
                }

            case "plant":
                {
                    if (target is null || target.IsFamilyDocument)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'plant' needs the copy to be open as a project (use 'open').");
                    }

                    // Renaming a level asks "rename the corresponding views?": the inventory answers No.
                    static void AnswerNo(object? sender, Autodesk.Revit.UI.Events.DialogBoxShowingEventArgs args)
                    {
                        if (args is Autodesk.Revit.UI.Events.TaskDialogShowingEventArgs task)
                        {
                            task.OverrideResult((int)TaskDialogResult.No);
                        }
                    }

                    app.DialogBoxShowing += AnswerNo;
                    try
                    {
                        return CanaryInventory.Plant(target, request.MaxPerCategory, DocumentResolver.GetId(target));
                    }
                    finally
                    {
                        app.DialogBoxShowing -= AnswerNo;
                    }
                }

            case "activeView":
                {
                    if (target is null)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'activeView' needs the copy to be open.");
                    }

                    return ActiveViewResult(target, target.ActiveView);
                }

            case "activateView":
                {
                    if (target is null || target.IsFamilyDocument)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'activateView' needs the copy to be open as a project.");
                    }

                    // The copy is made active first: a UIDocument can only change the view of the document that has the window.
                    UIDocument uiDocument = app.OpenAndActivateDocument(fullPath);
                    foreach (long id in request.ViewIds ?? [])
                    {
                        if (target.GetElement(new ElementId(id)) is not View { IsTemplate: false } view || view is ViewSchedule)
                        {
                            continue;
                        }

                        try
                        {
                            uiDocument.ActiveView = view;
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException)
                        {
                            continue;
                        }

                        if (target.ActiveView is { } active && active.Id == view.Id)
                        {
                            return ActiveViewResult(target, active);
                        }
                    }

                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'activateView' found no planted view it could activate.");
                }

            case "close":
                {
                    if (string.IsNullOrWhiteSpace(request.ActivatePath))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'close' requires 'activatePath'.");
                    }

                    if (target is null)
                    {
                        return new CanaryInventoryResult(null, [], 0, 0, new Dictionary<string, int>());
                    }

                    // Closing without saving is the point: the planted copy is never kept.
                    _ = app.OpenAndActivateDocument(Path.GetFullPath(request.ActivatePath!));
                    return new CanaryInventoryResult(null, [], 0, 0, new Dictionary<string, int>(), target.Close(false));
                }

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown canaryInventory action.");
        }
    }
    private static CanaryInventoryResult ActiveViewResult(Document document, View? view) =>
        new(DocumentResolver.GetId(document), [], 0, 0, new Dictionary<string, int>(), false, null, view is null ? null : RevitElements.ToInt64(view.Id), view?.Name);
}
#endif
