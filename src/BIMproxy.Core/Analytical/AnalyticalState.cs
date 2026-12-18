// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Analytical;

/// <summary>Names of the analytical enums as the contract writes them, and as the Revit API names them.</summary>
public static class AnalyticalNames
{
    /// <summary>Forces and moments a release can free, in the order of the flags.</summary>
    public static readonly string[] Dofs = ["fx", "fy", "fz", "mx", "my", "mz"];

    private const string RolePrefix = "StructuralRole";

    /// <summary>Gets the API name of a structural role named as in the contract.</summary>
    public static string RoleToApi(string name)
    {
        RequireOne(name, AnalyticalRoleNames.All, "structuralRole");
        return name == "unset" ? "Unset" : RolePrefix + Pascal(name);
    }

    /// <summary>Gets the contract name of a structural role named by the API.</summary>
    public static string RoleFromApi(string api) =>
        api.StartsWith(RolePrefix, StringComparison.Ordinal) ? Snake(api[RolePrefix.Length..]) : Snake(api);

    /// <summary>Gets the API name of an 'analyze as' value named as in the contract.</summary>
    public static string AnalyzeAsToApi(string name)
    {
        RequireOne(name, AnalyzeAsNames.All, "analyzeAs");
        return Pascal(name);
    }

    /// <summary>Gets the contract name of an 'analyze as' value named by the API.</summary>
    public static string AnalyzeAsFromApi(string api) => Snake(api);

    /// <summary>Gets the API name of a standard release type named as in the contract.</summary>
    public static string ReleaseTypeToApi(string name)
    {
        RequireOne(name, ["fixed", "pinned", "bending_moment"], "type");
        return Pascal(name);
    }

    /// <summary>Gets the contract name of a release type named by the API.</summary>
    public static string ReleaseTypeFromApi(string api) => Snake(api);

    /// <summary>Writes the released forces and moments as six flags, '1' for a released one.</summary>
    public static string Flags(IReadOnlyList<string> released)
    {
        if (released is null)
        {
            throw new ArgumentNullException(nameof(released));
        }

        foreach (string dof in released)
        {
            RequireOne(dof, Dofs, "released");
        }

        return new string(Dofs.Select(d => released.Contains(d, StringComparer.Ordinal) ? '1' : '0').ToArray());
    }

    /// <summary>Reads six flags as the names of the released forces and moments.</summary>
    public static IReadOnlyList<string> Released(string flags)
    {
        if (flags is null)
        {
            throw new ArgumentNullException(nameof(flags));
        }

        return flags.Length != Dofs.Length ? [] : Dofs.Where((_, i) => flags[i] == '1').ToList();
    }

    private static void RequireOne(string name, string[] allowed, string argument)
    {
        if (!allowed.Contains(name, StringComparer.Ordinal))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' is not one of the allowed values.",
                "Use one of: " + string.Join(", ", allowed) + ".");
        }
    }

    private static string Pascal(string snake) =>
        string.Concat(snake.Split('_').Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    private static string Snake(string pascal)
    {
        var text = new StringBuilder();
        foreach (char c in pascal)
        {
            if (char.IsUpper(c) && text.Length > 0)
            {
                _ = text.Append('_');
            }

            _ = text.Append(char.ToLowerInvariant(c));
        }

        return text.ToString();
    }
}

/// <summary>
/// The properties of an analytical member or panel that <c>create_structural_joint</c> changes, as Revit names them: written
/// to the undo record before the change, and read back from it. A null value is a property the element does not have.
/// </summary>
/// <param name="StartType">API name of the release type at the start, or null</param>
/// <param name="StartFlags">Six flags of the start release, '1' for a released force or moment</param>
/// <param name="EndType">API name of the release type at the end, or null</param>
/// <param name="EndFlags">Six flags of the end release</param>
/// <param name="Rotation">Cross-section rotation in radians, or null</param>
/// <param name="SectionTypeId">Id of the section type, -1 for none, or null</param>
/// <param name="Role">API name of the structural role</param>
/// <param name="AnalyzeAs">API name of the 'analyze as' value</param>
/// <param name="MaterialId">Material id, -1 for none</param>
/// <param name="Thickness">Panel thickness in internal feet, or null</param>
public sealed record AnalyticalState(
    string? StartType,
    string? StartFlags,
    string? EndType,
    string? EndFlags,
    double? Rotation,
    long? SectionTypeId,
    string? Role,
    string? AnalyzeAs,
    long? MaterialId,
    double? Thickness)
{
    private const string Header = "analytical";

    /// <summary>Gets a value indicating whether <paramref name="text"/> is a record written by <see cref="Encode"/>.</summary>
    public static bool IsEncoded(string? text) =>
        text is not null && text.StartsWith(Header + "\n", StringComparison.Ordinal);

    /// <summary>Writes the state, the header first and one <c>key|value</c> per line for each property set.</summary>
    /// <returns>The record</returns>
    public string Encode()
    {
        var text = new StringBuilder(Header).Append('\n');
        Add(text, "startType", StartType);
        Add(text, "startFlags", StartFlags);
        Add(text, "endType", EndType);
        Add(text, "endFlags", EndFlags);
        Add(text, "rotation", Rotation?.ToString("R", CultureInfo.InvariantCulture));
        Add(text, "sectionTypeId", SectionTypeId?.ToString(CultureInfo.InvariantCulture));
        Add(text, "role", Role);
        Add(text, "analyzeAs", AnalyzeAs);
        Add(text, "materialId", MaterialId?.ToString(CultureInfo.InvariantCulture));
        Add(text, "thickness", Thickness?.ToString("R", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    /// <summary>Reads a state written by <see cref="Encode"/>.</summary>
    /// <param name="text">The record</param>
    /// <returns>The state</returns>
    public static AnalyticalState Decode(string text)
    {
        if (!IsEncoded(text))
        {
            throw new FormatException("Invalid analytical record header.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in text.Split(['\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            int bar = line.IndexOf('|');
            if (bar <= 0)
            {
                throw new FormatException("Invalid analytical record: " + line);
            }

            values[line[..bar]] = line[(bar + 1)..];
        }

        return new AnalyticalState(
            Text(values, "startType"),
            Text(values, "startFlags"),
            Text(values, "endType"),
            Text(values, "endFlags"),
            Real(values, "rotation"),
            Whole(values, "sectionTypeId"),
            Text(values, "role"),
            Text(values, "analyzeAs"),
            Whole(values, "materialId"),
            Real(values, "thickness"));
    }

    private static void Add(StringBuilder text, string key, string? value)
    {
        if (value is not null)
        {
            _ = text.Append(key).Append('|').Append(value).Append('\n');
        }
    }

    private static string? Text(Dictionary<string, string> values, string key) => values.TryGetValue(key, out string? value) ? value : null;

    private static double? Real(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? value) ? double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture) : null;

    private static long? Whole(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? value) ? long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture) : null;
}
