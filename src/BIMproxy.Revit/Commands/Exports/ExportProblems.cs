// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools.Exports;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary>Builds the problems of an export. The reason can quote Revit's text (view, sheet or parameter names): free text.</summary>
internal static class ExportProblems
{
    /// <summary>Creates a problem whose reason is free text.</summary>
    internal static ExportProblem Of(long? viewId, string reason) =>
        new(viewId, new ModelText(reason, isTruncated: false, DataClass.FreeText));
}
