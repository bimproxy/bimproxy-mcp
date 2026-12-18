// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core.Settings;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Switches and closes the open documents for the integration tests (<c>activeDocument</c>, <c>closeDocument</c>).</summary>
internal sealed class DevDocumentMethods
{
    private readonly BimproxySettingsStore _settingsStore;

    public DevDocumentMethods(BimproxySettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
    }

    public static DevActiveDocumentResult HandleActiveDocument(UIApplication app, DevActiveDocumentParams request)
    {
        if (!string.IsNullOrWhiteSpace(request.Path))
        {
            string full = Path.GetFullPath(request.Path!);
            bool open = app.Application.Documents.Cast<Document>()
                .Any(d => !string.IsNullOrEmpty(d.PathName) && string.Equals(Path.GetFullPath(d.PathName), full, StringComparison.OrdinalIgnoreCase));
            if (open)
            {
                _ = app.OpenAndActivateDocument(full);
            }
        }

        return new DevActiveDocumentResult(app.ActiveUIDocument?.Document.PathName);
    }

    /// <summary>Closes, without saving, a document that open_document opened from an allowed folder (tests only)</summary>
    public DevCloseDocumentResult HandleCloseDocument(UIApplication app, DevCloseDocumentParams request)
    {
        if (string.IsNullOrWhiteSpace(request.Path) || string.IsNullOrWhiteSpace(request.ActivatePath))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'closeDocument' requires 'path' and 'activatePath'.");
        }

        var folders = new AllowedFolders(_settingsStore.Current.EffectiveFiles);
        if (folders.ToRelative(request.Path!) is null)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "closeDocument refuses a file outside the allowed folders.");
        }

        string fullPath = Path.GetFullPath(request.Path!);
        string fullActivate = Path.GetFullPath(request.ActivatePath!);
        Document? target = null;
        bool otherIsOpen = false;
        foreach (Document document in app.Application.Documents)
        {
            // A document with no path (never saved, or detached) cannot be matched to a file: never touch it.
            if (string.IsNullOrEmpty(document.PathName))
            {
                continue;
            }

            string openPath = Path.GetFullPath(document.PathName);
            if (string.Equals(openPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                target = document;
            }
            else if (string.Equals(openPath, fullActivate, StringComparison.OrdinalIgnoreCase))
            {
                otherIsOpen = true;
            }
        }

        if (target is null)
        {
            return new DevCloseDocumentResult(false);
        }

        if (!otherIsOpen)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'activatePath' must be another open document.");
        }

        if (target.IsModified)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "closeDocument refuses a document with unsaved changes: closing it without saving would lose them.");
        }

        _ = app.OpenAndActivateDocument(fullActivate);
        return new DevCloseDocumentResult(target.Close(false));
    }
}

internal sealed record DevCloseDocumentParams(string? Path = null, string? ActivatePath = null);

internal sealed record DevCloseDocumentResult(bool Closed);

internal sealed record DevActiveDocumentParams(string? Path = null);

internal sealed record DevActiveDocumentResult(string? Path);
#endif
