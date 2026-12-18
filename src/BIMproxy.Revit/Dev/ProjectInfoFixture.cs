// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Revit.Privacy;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Writes canary values into Project Information of the open working copy (<c>setProjectInfo</c>).</summary>
internal static class ProjectInfoFixture
{
    public static SetProjectInfoResult Set(UIApplication app, SetProjectInfoParams request)
    {
        Document document = app.ActiveUIDocument?.Document
            ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No active document is open.");
        WorkingCopy.Ensure(document);
        ProjectInfo info = document.ProjectInformation;

        // The values before the change, so that a test can put them back.
        var previous = new SetProjectInfoParams(info.ClientName, info.Name, info.Address, info.Author);
        using var transaction = new Transaction(document, "BIMproxy dev: set project information");
        transaction.Start();
        if (request.ClientName is not null)
        {
            info.ClientName = request.ClientName;
        }

        if (request.ProjectName is not null)
        {
            info.Name = request.ProjectName;
        }

        if (request.Address is not null)
        {
            info.Address = request.Address;
        }

        if (request.Author is not null)
        {
            info.Author = request.Author;
        }

        transaction.Commit();
        return new SetProjectInfoResult(SensitiveValueHarvester.ProjectKeyOf(document), previous);
    }
}

internal sealed record SetProjectInfoParams(string? ClientName, string? ProjectName, string? Address, string? Author);

internal sealed record SetProjectInfoResult(string ProjectKey, SetProjectInfoParams Previous);
#endif
