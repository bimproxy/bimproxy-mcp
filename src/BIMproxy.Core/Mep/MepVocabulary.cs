// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Tools.Mep;

namespace BIMproxy.Core.Mep;

/// <summary>Contract names of MEP values and the names of the Revit enumerations they map to.</summary>
public static class MepVocabulary
{
    private static readonly char[] Underscore = ['_'];

    /// <summary>Gets the Revit <c>RoutingPreferenceRuleGroupType</c> name of a routing group, or null when unknown.</summary>
    public static string? RoutingGroupToRevit(string? group) =>
        group is not null && RoutingGroups.All.Contains(group, StringComparer.Ordinal) ? Pascal(group) : null;

    /// <summary>Gets the contract name of a Revit <c>RoutingPreferenceRuleGroupType</c> name.</summary>
    public static string RoutingGroupFromRevit(string revitName) => Snake(revitName);

    /// <summary>Gets the Revit <c>ElectricalSystemType</c> name of a circuit type (default power), or null when unknown.</summary>
    public static string? CircuitTypeToRevit(string? circuitType) => circuitType switch
    {
        null or CircuitTypes.Power => "PowerCircuit",
        _ when CircuitTypes.All.Contains(circuitType, StringComparer.Ordinal) => Pascal(circuitType),
        _ => null,
    };

    /// <summary>Turns <c>snake_case</c> into <c>PascalCase</c>.</summary>
    public static string Pascal(string snake)
    {
        var builder = new StringBuilder(snake.Length);
        foreach (string part in snake.Split(Underscore, StringSplitOptions.RemoveEmptyEntries))
        {
            builder.Append(char.ToUpperInvariant(part[0])).Append(part, 1, part.Length - 1);
        }

        return builder.ToString();
    }

    /// <summary>Turns <c>PascalCase</c> into <c>snake_case</c>.</summary>
    public static string Snake(string pascal)
    {
        var builder = new StringBuilder(pascal.Length + 8);
        for (int i = 0; i < pascal.Length; i++)
        {
            char c = pascal[i];
            if (char.IsUpper(c) && i > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    /// <summary>Joins ids into an undo payload (comma separated).</summary>
    public static string JoinIds(IEnumerable<long> ids) => string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Reads ids written by <see cref="JoinIds"/>; malformed parts are skipped.</summary>
    public static List<long> SplitIds(string? text)
    {
        var ids = new List<long>();
        foreach (string part in (text ?? string.Empty).Split(','))
        {
            if (long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out long id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }
}

/// <summary>A routing preference rule as kept in an undo record (sizes in internal feet).</summary>
/// <param name="Group">Revit group name</param>
/// <param name="Index">Index in the group</param>
/// <param name="PartId">Part id</param>
/// <param name="MinFeet">Smallest size, or null</param>
/// <param name="MaxFeet">Largest size, or null</param>
/// <param name="Description">Rule description</param>
public sealed record RoutingRulePayload(string Group, int Index, long PartId, double? MinFeet, double? MaxFeet, string Description)
{
    private static readonly char[] Semicolon = [';'];

    /// <summary>Writes the rule as <c>group;index;partId;min;max;description</c> (the description may hold semicolons).</summary>
    public string Encode() => string.Join(
        ";",
        Group,
        Index.ToString(CultureInfo.InvariantCulture),
        PartId.ToString(CultureInfo.InvariantCulture),
        MinFeet?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty,
        MaxFeet?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty,
        Description);

    /// <summary>Reads a rule written by <see cref="Encode"/>, or null when malformed.</summary>
    public static RoutingRulePayload? Decode(string? text)
    {
        string[] parts = (text ?? string.Empty).Split(Semicolon, 6);
        if (parts.Length != 6
            || parts[0].Length == 0
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
            || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long partId)
            || !TryOptional(parts[3], out double? min)
            || !TryOptional(parts[4], out double? max))
        {
            return null;
        }

        return new RoutingRulePayload(parts[0], index, partId, min, max, parts[5]);
    }

    private static bool TryOptional(string text, out double? value)
    {
        value = null;
        if (text.Length == 0)
        {
            return true;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }
}
