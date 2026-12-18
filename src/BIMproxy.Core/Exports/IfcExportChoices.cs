// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Exports;

/// <summary>The IFC options of an export, checked: what the exporter is told, by option name.</summary>
public sealed record IfcExportChoices(
    bool? BaseQuantities,
    int? SpaceBoundaries,
    bool? SplitWallsAndColumns,
    IReadOnlyList<string> PropertySets,
    IReadOnlyList<string> Extras,
    string? MappingFile,
    string? UserPsetsFile)
{
    private static readonly Dictionary<string, string> PropertySetOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["revit"] = "ExportInternalRevitPropertySets",
        ["common"] = "ExportIFCCommonPropertySets",
        ["schedules"] = "ExportSchedulesAsPsets",
        ["user"] = "ExportUserDefinedPsets",
    };

    private static readonly Dictionary<string, string> ExtraOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["boundingBox"] = "ExportBoundingBox",
        ["linkedFiles"] = "ExportLinkedFiles",
        ["2dElements"] = "Export2DElements",
        ["roomsInView"] = "ExportRoomsInView",
        ["partsAsElements"] = "ExportPartsAsBuildingElements",
        ["siteElevation"] = "IncludeSiteElevation",
    };

    /// <summary>Gets whether no IFC option was given.</summary>
    public bool IsEmpty =>
        BaseQuantities is null && SpaceBoundaries is null && SplitWallsAndColumns is null
        && PropertySets.Count == 0 && Extras.Count == 0 && MappingFile is null && UserPsetsFile is null;

    /// <summary>Checks the IFC arguments of a request.</summary>
    public static IfcExportChoices Check(
        bool? baseQuantities,
        int? spaceBoundaries,
        bool? split,
        IReadOnlyList<string>? propertySets,
        IReadOnlyList<string>? extras,
        string? mappingFile,
        string? userPsetsFile)
    {
        if (spaceBoundaries is < 0 or > 2)
        {
            throw Invalid("'ifcSpaceBoundaries' must be 0, 1 or 2.", "Use 0 for none, 1 for the first level, 2 for the second.");
        }

        List<string> sets = Names(propertySets, PropertySetOptions, "ifcPropertySets");
        List<string> more = Names(extras, ExtraOptions, "ifcExtras");
        string? mapping = Text(mappingFile);
        string? user = Text(userPsetsFile);
        if (sets.Contains("user", StringComparer.OrdinalIgnoreCase) && user is null)
        {
            throw Invalid("The 'user' property sets need a file.", "Pass 'ifcUserPsetsFile', a .txt file below 'folder'.");
        }

        if (user is not null && !sets.Contains("user", StringComparer.OrdinalIgnoreCase))
        {
            throw Invalid("'ifcUserPsetsFile' is only used with the 'user' property sets.", "Add 'user' to 'ifcPropertySets' or remove the file.");
        }

        return new IfcExportChoices(baseQuantities, spaceBoundaries, split, sets, more, mapping, user);
    }

    /// <summary>Gets the exporter options that are set, by option name and value, files left out.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ToOptions()
    {
        var options = new List<KeyValuePair<string, string>>();
        if (PropertySets.Count > 0)
        {
            // Only the sets asked for are on: the exporter keeps its own defaults for the others.
            foreach (KeyValuePair<string, string> pair in PropertySetOptions)
            {
                options.Add(new(pair.Value, PropertySets.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) ? "true" : "false"));
            }
        }

        foreach (string extra in Extras)
        {
            options.Add(new(ExtraOptions[extra], "true"));
        }

        return options;
    }

    private static List<string> Names(IReadOnlyList<string>? given, Dictionary<string, string> allowed, string argument)
    {
        var result = new List<string>();
        foreach (string? raw in given ?? [])
        {
            string? name = Text(raw);
            string? match = name is null ? null : allowed.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'" + argument + "' holds an unknown name.",
                    "Use only: " + string.Join(", ", allowed.Keys) + ".");
            }

            if (!result.Contains(match))
            {
                result.Add(match);
            }
        }

        return result;
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
