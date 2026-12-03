// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>Curtain wall options of <c>create_wall</c> after validation.</summary>
/// <param name="VerticalSpacingMetres">Spacing between vertical grid lines, or null.</param>
/// <param name="HorizontalSpacingMetres">Spacing between horizontal grid lines, or null.</param>
/// <param name="MullionType">Mullion type for interior and border mullions, or null.</param>
internal sealed record CurtainOptions(double? VerticalSpacingMetres, double? HorizontalSpacingMetres, MullionType? MullionType);

/// <summary>Helpers of <c>create_wall</c> for curtain walls (grid and mullions on a type copy) and mullion lookup.</summary>
internal static class SpecialWallSupport
{
    private const int MaxListedTypes = 50;

    /// <summary>Largest accepted grid spacing in metres.</summary>
    public const double MaxGridSpacingMetres = 100.0;

    /// <summary>Value of the grid <c>Layout</c> type parameter that means "Fixed Distance".</summary>
    private const int FixedDistanceLayout = 1;

    /// <summary>Validates the grid and mullion arguments of a curtain wall.</summary>
    /// <param name="document">Target document.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="wallType">Resolved wall type.</param>
    /// <param name="vertical">Vertical grid spacing in metres, or null.</param>
    /// <param name="horizontal">Horizontal grid spacing in metres, or null.</param>
    /// <param name="mullionTypeId">Mullion type id, or null.</param>
    /// <returns>The options, or null when none was requested.</returns>
    public static CurtainOptions? Validate(
        Document document,
        ModelTextFactory text,
        WallType wallType,
        double? vertical,
        double? horizontal,
        long? mullionTypeId)
    {
        bool any = vertical is not null || horizontal is not null || mullionTypeId is not null;
        if (!any)
        {
            return null;
        }

        if (wallType.Kind != WallKind.Curtain)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Grid spacing and mullion type apply to curtain walls only.",
                "Pass a curtain wall type (list_types, OST_Walls) or remove 'verticalGridSpacing', 'horizontalGridSpacing' and the mullion arguments.",
                ErrorDetails.Technical(("wallKind", wallType.Kind.ToString())));
        }

        CheckSpacing(vertical, "verticalGridSpacing");
        CheckSpacing(horizontal, "horizontalGridSpacing");
        MullionType? mullion = ResolveMullionType(document, text, mullionTypeId);
        var options = new CurtainOptions(vertical, horizontal, mullion);

        // NamingUtils.IsValidName: since Revit 2015. Square brackets and other characters are forbidden in Revit names.
        if (!NamingUtils.IsValidName(GridTypeBaseName(wallType, options)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The name of the curtain wall type copy would contain characters prohibited by Revit.",
                "Rename the source wall type without the characters \\ : { } [ ] | ; < > ? ` ~.");
        }

        return options;
    }

    /// <summary>Returns the copy of <paramref name="source"/> that carries the requested grid and mullions, creating it when missing.</summary>
    /// <param name="context">Write context (records the created type).</param>
    /// <param name="source">The requested curtain wall type, never edited.</param>
    /// <param name="options">Validated options.</param>
    /// <typeparam name="TRequest">Request type of the write context.</typeparam>
    /// <returns>The type to create the wall with.</returns>
    public static WallType EnsureGridType<TRequest>(WriteContext<TRequest> context, WallType source, CurtainOptions options)
        where TRequest : BIMproxy.Contracts.Requests.WriteRequest
    {
        Document document = context.Document.Document;
        (WallType? existing, string name) = FindOrName(document, source, options);
        if (existing is not null)
        {
            return existing;
        }

        WallType copy;
        try
        {
            // ElementType.Duplicate(string): old API.
            copy = (WallType)source.Duplicate(name);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the name of the curtain wall type copy.",
                "Rename the source wall type, or create the wall without grid spacing and mullion type.",
                ex);
        }

        context.RecordCreated(copy);

        if (options.VerticalSpacingMetres is { } v)
        {
            SetGrid(copy, BuiltInParameter.SPACING_LAYOUT_VERT, BuiltInParameter.SPACING_LENGTH_VERT, v, "vertical");
        }

        if (options.HorizontalSpacingMetres is { } h)
        {
            SetGrid(copy, BuiltInParameter.SPACING_LAYOUT_HORIZ, BuiltInParameter.SPACING_LENGTH_HORIZ, h, "horizontal");
        }

        if (options.MullionType is { } mullion)
        {
            SetMullion(copy, BuiltInParameter.AUTO_MULLION_INTERIOR_VERT, mullion, required: true);
            SetMullion(copy, BuiltInParameter.AUTO_MULLION_INTERIOR_HORIZ, mullion, required: true);
            SetMullion(copy, BuiltInParameter.AUTO_MULLION_BORDER1_VERT, mullion, required: false);
            SetMullion(copy, BuiltInParameter.AUTO_MULLION_BORDER2_VERT, mullion, required: false);
            SetMullion(copy, BuiltInParameter.AUTO_MULLION_BORDER1_HORIZ, mullion, required: false);
            SetMullion(copy, BuiltInParameter.AUTO_MULLION_BORDER2_HORIZ, mullion, required: false);
        }

        return copy;
    }

    /// <summary>True when the grid type copy for these options already exists (used by the dry run).</summary>
    /// <param name="document">Target document.</param>
    /// <param name="source">Requested curtain wall type.</param>
    /// <param name="options">Validated options.</param>
    /// <returns>True when a copy named like the one that would be created exists.</returns>
    public static bool GridTypeExists(Document document, WallType source, CurtainOptions options) =>
        FindOrName(document, source, options).Existing is not null;

    /// <summary>Sets a parameter when it exists and is writable; returns whether it was set.</summary>
    /// <param name="element">Element that owns the parameter.</param>
    /// <param name="parameter">Built-in parameter.</param>
    /// <param name="value">Element id value.</param>
    /// <returns>True when the value was set.</returns>
    public static bool TrySetId(Element element, BuiltInParameter parameter, ElementId value) =>
        element.get_Parameter(parameter) is { IsReadOnly: false } p && p.Set(value);

    /// <summary>Sets a parameter when it exists and is writable; returns whether it was set.</summary>
    /// <param name="element">Element that owns the parameter.</param>
    /// <param name="parameter">Built-in parameter.</param>
    /// <param name="value">Length in feet.</param>
    /// <returns>True when the value was set.</returns>
    public static bool TrySetDouble(Element element, BuiltInParameter parameter, double value) =>
        element.get_Parameter(parameter) is { IsReadOnly: false } p && p.Set(value);

    private static void CheckSpacing(double? value, string name)
    {
        if (value is { } v && (double.IsNaN(v) || double.IsInfinity(v) || v <= 0 || v > MaxGridSpacingMetres))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + name + "' must be a number of metres greater than 0 and at most 100.",
                "For example 1.5.");
        }
    }

    private static string GridTypeBaseName(WallType source, CurtainOptions options)
    {
        string v = options.VerticalSpacingMetres is { } vs ? "V" + Mm(vs) : string.Empty;
        string h = options.HorizontalSpacingMetres is { } hs ? " H" + Mm(hs) : string.Empty;
        string m = options.MullionType is { } mt ? " M" + RevitElements.ToInt64(mt.Id).ToString(CultureInfo.InvariantCulture) : string.Empty;
        return source.Name + " (BIMproxy grid " + (v + h + m).Trim() + ")";
    }

    /// <summary>Finds a copy of the source type whose grid and mullions match, or the first free numbered name for a new copy.</summary>
    private static (WallType? Existing, string Name) FindOrName(Document document, WallType source, CurtainOptions options)
    {
        string baseName = GridTypeBaseName(source, options);
        using var elementCollector1 = new FilteredElementCollector(document);
        Dictionary<string, WallType> byName = elementCollector1
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .GroupBy(static wt => wt.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        for (int n = 1; n < 1000; n++)
        {
            string name = n == 1 ? baseName : baseName + " " + n.ToString(CultureInfo.InvariantCulture);
            if (!byName.TryGetValue(name, out WallType? candidate))
            {
                return (null, name);
            }

            if (Matches(candidate, options))
            {
                return (candidate, name);
            }
        }

        throw new BimproxyException(ErrorCodes.RevitFailure, "Too many copies of this curtain wall type exist.", "Purge unused wall types, then retry.");
    }

    private static bool Matches(WallType type, CurtainOptions options)
    {
        const double lengthTolerance = 1e-6;
        if (options.VerticalSpacingMetres is { } v
            && !GridMatches(type, BuiltInParameter.SPACING_LAYOUT_VERT, BuiltInParameter.SPACING_LENGTH_VERT, v, lengthTolerance))
        {
            return false;
        }

        if (options.HorizontalSpacingMetres is { } h
            && !GridMatches(type, BuiltInParameter.SPACING_LAYOUT_HORIZ, BuiltInParameter.SPACING_LENGTH_HORIZ, h, lengthTolerance))
        {
            return false;
        }

        if (options.MullionType is { } mullion)
        {
            BuiltInParameter[] all =
            [
                BuiltInParameter.AUTO_MULLION_INTERIOR_VERT,
                BuiltInParameter.AUTO_MULLION_INTERIOR_HORIZ,
                BuiltInParameter.AUTO_MULLION_BORDER1_VERT,
                BuiltInParameter.AUTO_MULLION_BORDER2_VERT,
                BuiltInParameter.AUTO_MULLION_BORDER1_HORIZ,
                BuiltInParameter.AUTO_MULLION_BORDER2_HORIZ,
            ];
            foreach (BuiltInParameter parameter in all)
            {
                if (type.get_Parameter(parameter) is { } p && p.AsElementId() != mullion.Id)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool GridMatches(WallType type, BuiltInParameter layout, BuiltInParameter length, double metres, double tolerance) =>
        type.get_Parameter(layout) is { } l && l.AsInteger() == FixedDistanceLayout
        && type.get_Parameter(length) is { } s && Math.Abs(s.AsDouble() - WallSupport.MetresToFeet(metres)) <= tolerance;

    private static string Mm(double metres) =>
        Math.Round(metres * 1000.0).ToString(CultureInfo.InvariantCulture);

    private static void SetGrid(WallType type, BuiltInParameter layout, BuiltInParameter length, double metres, string axis)
    {
        bool layoutSet = type.get_Parameter(layout) is { IsReadOnly: false } l && l.Set(FixedDistanceLayout);
        bool lengthSet = TrySetDouble(type, length, WallSupport.MetresToFeet(metres));
        if (!layoutSet || !lengthSet)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to set the " + axis + " grid of this curtain wall type.",
                "Create the wall without grid spacing, or pick a curtain wall type that exposes its grid layout.");
        }
    }

    private static void SetMullion(WallType type, BuiltInParameter parameter, MullionType mullion, bool required)
    {
        bool set = TrySetId(type, parameter, mullion.Id);
        if (!set && required)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to set the mullion type of this curtain wall type.",
                "Create the wall without a mullion type, or pick a curtain wall type that exposes its mullions.");
        }
    }

    private static MullionType? ResolveMullionType(Document document, ModelTextFactory text, long? typeId)
    {
        if (typeId is not { } id)
        {
            return null;
        }

        using var elementCollector2 = new FilteredElementCollector(document);
        List<MullionType> all = elementCollector2
            .OfClass(typeof(MullionType))
            .Cast<MullionType>()
            .OrderBy(static t => t.Name, StringComparer.Ordinal)
            .ThenBy(static t => RevitElements.ToInt64(t.Id))
            .ToList();

        MullionType? found = all.FirstOrDefault(t => RevitElements.ToInt64(t.Id) == id);
        if (found is not null)
        {
            return found;
        }

        string listed = all.Count == 0
            ? "(none)"
            : string.Join(
                ", ",
                all.Take(MaxListedTypes).Select(static t => t.Name + " (id " + RevitElements.ToInt64(t.Id).ToString(CultureInfo.InvariantCulture) + ")"));
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "No mullion type matches 'mullionTypeId'.",
            "Pick one of the mullion types in details.availableMullionTypes (or call list_types with category 'OST_CurtainWallMullions').",
            new Dictionary<string, BIMproxy.Contracts.Model.ModelText>(StringComparer.Ordinal)
            {
                ["availableMullionTypes"] = text.Create(listed, DataClass.Technical),
            });
    }
}
