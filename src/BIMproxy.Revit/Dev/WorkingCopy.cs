// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.IO;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Guard of the dev methods that change a document: only a saved test model copy inside <c>tests/models/.work/</c>.</summary>
internal static class WorkingCopy
{
    public static void Ensure(Document document)
    {
        if (document.IsFamilyDocument || string.IsNullOrEmpty(document.PathName))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Dev mutation only operates on a saved test model copy inside tests/models/.work/.");
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(document.PathName));
        if (!string.Equals(Path.GetFileName(directory), ".work", StringComparison.OrdinalIgnoreCase))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Dev mutation refuses to modify a document outside tests/models/.work/.");
        }
    }
}
#endif
