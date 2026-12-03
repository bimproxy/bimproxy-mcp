// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>Decides when a built-in parameter label or category name is Revit interface text (<see cref="DataClass.RevitUi"/>).</summary>
public static class RevitUiText
{
    /// <summary>
    /// Returns <see cref="DataClass.RevitUi"/> only when the name of the document equals (ordinal) the fixed label Revit
    /// gives to the built-in identifier; any other name (renamed category, DWG import, odd case) stays
    /// <see cref="DataClass.Technical"/> and keeps being masked.
    /// </summary>
    /// <param name="name">Name found in the document.</param>
    /// <param name="fixedBuiltInLabel">Label of the built-in identifier in the running Revit language, or null when unknown.</param>
    /// <returns>The data class to give to the name.</returns>
    public static DataClass Classify(string? name, string? fixedBuiltInLabel) =>
        !string.IsNullOrEmpty(name) && fixedBuiltInLabel is not null && string.Equals(name, fixedBuiltInLabel, StringComparison.Ordinal)
            ? DataClass.RevitUi
            : DataClass.Technical;
}
