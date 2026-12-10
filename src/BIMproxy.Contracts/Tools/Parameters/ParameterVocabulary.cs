// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;

namespace BIMproxy.Contracts.Tools.Parameters;

/// <summary>
/// Short, language-independent names of the parameter data types and parameter groups that the parameter tools
/// accept and report. The Revit side maps each name to a <c>ForgeTypeId</c> (<c>SpecTypeId</c> or
/// <c>GroupTypeId</c>).
/// </summary>
public static class ParameterVocabulary
{
    /// <summary>Gets the group used when none is given.</summary>
    public const string DefaultGroup = "data";

    /// <summary>Gets the name of the group created in a shared parameter file when none is given.</summary>
    public const string DefaultFileGroup = "BIMproxy";

    /// <summary>Gets the data types of project and shared parameters.</summary>
    public static IReadOnlyList<string> DataTypes { get; } =
    [
        "text", "multiline_text", "integer", "number", "length", "area", "volume", "angle", "yes_no", "url", "material",
    ];

    /// <summary>Gets the data types of global parameters (no text lines, URLs or materials).</summary>
    public static IReadOnlyList<string> GlobalDataTypes { get; } =
    [
        "text", "integer", "number", "length", "area", "volume", "angle", "yes_no",
    ];

    /// <summary>Gets the parameter groups (the sections of the Properties palette).</summary>
    public static IReadOnlyList<string> Groups { get; } =
    [
        "identity_data", "data", "general", "text", "constraints", "construction", "graphics", "materials", "phasing",
        "structural", "mechanical", "electrical", "plumbing", "fire_protection", "visibility", "ifc", "pattern",
        "green_building", "title",
    ];
}
