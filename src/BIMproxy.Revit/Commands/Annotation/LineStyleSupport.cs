// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>
/// Reading of line styles and line patterns, and the undo of their changes (<see cref="UndoOperationKind.RestoreLineStyle"/>),
/// shared by <c>list_line_styles</c> and <c>manage_line_styles</c>. A line style is a subcategory of the Lines category; the
/// element that stands for it is its projection <see cref="GraphicsStyle"/>.
/// </summary>
internal static class LineStyleSupport
{
    /// <summary>Key: line colour (packed 0xRRGGBB in IntValue).</summary>
    public const string KeyColor = "color";

    /// <summary>Key: projection line weight (IntValue).</summary>
    public const string KeyWeight = "weight";

    /// <summary>Key: projection line pattern id (ElementIdValue).</summary>
    public const string KeyPattern = "pattern";

    /// <summary>Key: style name (StringValue).</summary>
    public const string KeyName = "name";

    /// <summary>Key: the style was created by the call and is deleted again.</summary>
    public const string KeyCreate = "create";

    /// <summary>Key: the segments of a line pattern (StringValue).</summary>
    public const string KeySegments = "segments";

    /// <summary>Name of the solid line pattern.</summary>
    public const string SolidName = "Solid";

    /// <summary>Smallest line weight number.</summary>
    public const int MinWeight = 1;

    /// <summary>Largest line weight number.</summary>
    public const int MaxWeight = 16;

    /// <summary>Gets the Lines category.</summary>
    /// <param name="document">Document.</param>
    /// <returns>The category.</returns>
    public static Category GetLinesCategory(Document document) =>
        // Categories.get_Item(BuiltInCategory): since Revit 2011.
        document.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);

    /// <summary>Reads the line styles of the document.</summary>
    /// <param name="document">Document.</param>
    /// <returns>The styles, sorted by name.</returns>
    public static List<LineStyle> ReadStyles(Document document)
    {
        var styles = new List<LineStyle>();
        foreach (Category sub in GetLinesCategory(document).SubCategories)
        {
            // Category.GetGraphicsStyle: since Revit 2011.
            if (sub.GetGraphicsStyle(GraphicsStyleType.Projection) is { } style)
            {
                styles.Add(new LineStyle(sub, style));
            }
        }

        return [.. styles.OrderBy(s => s.Category.Name, StringComparer.Ordinal).ThenBy(s => RevitElements.ToInt64(s.Style.Id))];
    }

    /// <summary>Finds a line style by name (case-insensitive).</summary>
    /// <param name="document">Document.</param>
    /// <param name="name">Style name.</param>
    /// <returns>The style, or null.</returns>
    public static LineStyle? FindStyle(Document document, string name)
    {
        foreach (Category sub in GetLinesCategory(document).SubCategories)
        {
            if (string.Equals(sub.Name, name, StringComparison.OrdinalIgnoreCase) && sub.GetGraphicsStyle(GraphicsStyleType.Projection) is { } style)
            {
                return new LineStyle(sub, style);
            }
        }

        return null;
    }

    /// <summary>Gets every line pattern of the document, except the solid one.</summary>
    /// <param name="document">Document.</param>
    /// <returns>The patterns, sorted by name.</returns>
    public static List<LinePatternElement> ReadPatterns(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return [.. collector.OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>()
            .Where(p => p.Id != LinePatternElement.GetSolidPatternId())
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ThenBy(p => RevitElements.ToInt64(p.Id))];
    }

    /// <summary>Finds a line pattern by name (case-insensitive), as the document names it.</summary>
    /// <param name="document">Document.</param>
    /// <param name="name">Pattern name.</param>
    /// <returns>The pattern, or null.</returns>
    public static LinePatternElement? FindPattern(Document document, string name) =>
        ReadPatterns(document).FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Counts the curve elements that use each line style.</summary>
    /// <param name="document">Document.</param>
    /// <returns>Number of curve elements by id of the graphics style.</returns>
    public static Dictionary<long, int> CountUsage(Document document)
    {
        var counts = new Dictionary<long, int>();
        foreach (CurveElement curve in CurvesOf(document))
        {
            if (StyleIdOf(curve) is { } id)
            {
                counts[id] = counts.TryGetValue(id, out int n) ? n + 1 : 1;
            }
        }

        return counts;
    }

    /// <summary>Gets the curve elements that use a line style.</summary>
    /// <param name="document">Document.</param>
    /// <param name="style">The graphics style of the line style.</param>
    /// <returns>The curve elements.</returns>
    public static List<CurveElement> CurvesUsing(Document document, GraphicsStyle style)
    {
        long wanted = RevitElements.ToInt64(style.Id);
        return [.. CurvesOf(document).Where(c => StyleIdOf(c) == wanted)];
    }

    /// <summary>Gets the name of a line pattern id.</summary>
    /// <param name="document">Document.</param>
    /// <param name="id">The id stored on a style.</param>
    /// <returns>'Solid', the pattern name, or null when none is stored or it is not known.</returns>
    public static string? PatternName(Document document, ElementId id)
    {
        if (id is null || id == ElementId.InvalidElementId)
        {
            return null;
        }

        if (id == LinePatternElement.GetSolidPatternId())
        {
            return SolidName;
        }

        return document.GetElement(id) is LinePatternElement pattern ? pattern.Name : null;
    }

    /// <summary>Reads the segments of a line pattern as contract values (metres).</summary>
    /// <param name="pattern">The pattern element.</param>
    /// <returns>The segments.</returns>
    public static List<LinePatternSegmentInfo> ReadSegments(LinePatternElement pattern) =>
        [.. pattern.GetLinePattern().GetSegments().Select(s => new LinePatternSegmentInfo(
            KindName(s.Type),
            s.Type == LinePatternSegmentType.Dot ? 0 : Math.Round(s.Length * ParameterWriteConverter.MetresPerFoot, 6)))];

    /// <summary>Converts segments of the contract to Revit segments (internal feet).</summary>
    /// <param name="kinds">Kinds.</param>
    /// <param name="lengthsInMetres">Lengths in metres (ignored for dots).</param>
    /// <returns>The Revit segments.</returns>
    public static List<LinePatternSegment> ToSegments(IReadOnlyList<string> kinds, IReadOnlyList<double> lengthsInMetres)
    {
        var result = new List<LinePatternSegment>(kinds.Count);
        for (int i = 0; i < kinds.Count; i++)
        {
            LinePatternSegmentType type = KindType(kinds[i]);
            result.Add(new LinePatternSegment(type, type == LinePatternSegmentType.Dot ? 0 : lengthsInMetres[i] / ParameterWriteConverter.MetresPerFoot));
        }

        return result;
    }

    /// <summary>Encodes segments for the undo record.</summary>
    /// <param name="segments">The segments.</param>
    /// <returns>The text.</returns>
    public static string EncodeSegments(IEnumerable<LinePatternSegment> segments) =>
        string.Join(";", segments.Select(s => KindName(s.Type) + ":" + s.Length.ToString("R", CultureInfo.InvariantCulture)));

    /// <summary>Formats a Revit colour as '#RRGGBB'.</summary>
    /// <param name="color">The colour.</param>
    /// <returns>The text.</returns>
    public static string ToHex(Color? color) =>
        color is null || !color.IsValid ? "#000000" : new HexColor(color.Red, color.Green, color.Blue).ToString();

    /// <summary>Gets the projection line weight of a style.</summary>
    /// <param name="category">The subcategory.</param>
    /// <returns>The weight, or null when none is stored.</returns>
    public static int? WeightOf(Category category)
    {
        // Category.GetLineWeight: no <since> tag in the reference (old API); null when the category stores none.
        int? weight = category.GetLineWeight(GraphicsStyleType.Projection);
        return weight;
    }

    /// <summary>Projects a line style to its contract shape.</summary>
    /// <param name="document">Document.</param>
    /// <param name="style">The style.</param>
    /// <param name="usage">Usage counts by graphics style id, or null when not counted.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The description.</returns>
    public static LineStyleInfo ToInfo(Document document, LineStyle style, IReadOnlyDictionary<long, int>? usage, ModelTextFactory text)
    {
        string? pattern = PatternName(document, style.Category.GetLinePatternId(GraphicsStyleType.Projection));
        long id = RevitElements.ToInt64(style.Style.Id);
        return new LineStyleInfo(
            RevitElements.ToRef(style.Style),
            text.Create(style.Category.Name, DataClass.Technical),
            style.IsBuiltIn,
            ToHex(style.Category.LineColor),
            WeightOf(style.Category),
            pattern is null ? null : text.Create(pattern, DataClass.Technical),
            usage is null ? null : usage.TryGetValue(id, out int count) ? count : 0);
    }

    /// <summary>Applies one recorded inverse operation of kind <see cref="UndoOperationKind.RestoreLineStyle"/>.</summary>
    /// <param name="document">Document.</param>
    /// <param name="element">The graphics style of a line style, or a line pattern.</param>
    /// <param name="op">The operation.</param>
    public static void Undo(Document document, Element element, UndoOperation op)
    {
        string key = op.ParameterKey ?? string.Empty;
        try
        {
            if (element is LinePatternElement pattern)
            {
                if (key == KeySegments && op.StringValue is { } encoded)
                {
                    var restored = new LinePattern(pattern.Name);
                    restored.SetSegments(DecodeSegments(encoded));
                    pattern.SetLinePattern(restored);
                }

                return;
            }

            if (element is not GraphicsStyle { GraphicsStyleCategory: { } category })
            {
                return;
            }

            switch (key)
            {
                case KeyColor:
                    int packed = op.IntValue ?? throw Unrestorable(key);
                    category.LineColor = new Color((byte)((packed >> 16) & 0xFF), (byte)((packed >> 8) & 0xFF), (byte)(packed & 0xFF));
                    break;
                case KeyWeight:
                    category.SetLineWeight(op.IntValue ?? throw Unrestorable(key), GraphicsStyleType.Projection);
                    break;
                case KeyPattern:
                    category.SetLinePatternId(new ElementId(op.ElementIdValue ?? throw Unrestorable(key)), GraphicsStyleType.Projection);
                    break;
                case KeyName:
                    Rename(document, category, element, op.StringValue ?? throw Unrestorable(key));
                    break;
                case KeyCreate:
                    // Curves drawn with the style since it was created would be deleted or moved with it: refuse.
                    if (CurvesUsing(document, (GraphicsStyle)element).Count > 0)
                    {
                        throw new BimproxyException(
                            ErrorCodes.UndoConflict,
                            "Curve elements use the line style that this action created, so an undo cannot delete it.",
                            UndoConflictEvaluator.CtrlZHint);
                    }

                    _ = document.Delete(category.Id);
                    break;
                default:
                    throw Unrestorable(key);
            }
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Conflict(key, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Conflict(key, ex);
        }
    }

    /// <summary>
    /// Renames a line style. <c>Category.Name</c> is read-only: the name is changed on the graphics style, and when Revit
    /// refuses that, on the element that holds the subcategory.
    /// </summary>
    /// <param name="document">Document.</param>
    /// <param name="category">The subcategory.</param>
    /// <param name="style">The projection graphics style.</param>
    /// <param name="newName">The new name.</param>
    public static void Rename(Document document, Category category, Element style, string newName)
    {
        try
        {
            style.Name = newName;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            RenameCategoryElement(document, category, newName, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            RenameCategoryElement(document, category, newName, ex);
        }
    }

    private static void RenameCategoryElement(Document document, Category category, string newName, Exception first)
    {
        // Element.Name (set) on the element of the subcategory id: old API; null when Revit has no such element.
        Element element = document.GetElement(category.Id)
            ?? throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to rename the line style (" + first.GetType().Name + ": " + first.Message + ").",
                "Rename it in Revit (Manage > Object Styles), or create a new style. Nothing was changed.",
                ErrorDetails.Technical(("revitException", first.GetType().FullName ?? first.GetType().Name), ("revitMessage", first.Message)));
        element.Name = newName;
    }

    private static BimproxyException Unrestorable(string key) =>
        new(
            ErrorCodes.UndoConflict,
            "The undo record has no previous value for the line style aspect '" + key + "'.",
            UndoConflictEvaluator.CtrlZHint);

    private static BimproxyException Conflict(string key, Exception ex) =>
        new(
            ErrorCodes.UndoConflict,
            "Revit refused to restore the previous line style value '" + key + "'.",
            UndoConflictEvaluator.CtrlZHint,
            ex);

    private static IEnumerable<CurveElement> CurvesOf(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return [.. collector.OfClass(typeof(CurveElement)).Cast<CurveElement>()];
    }

    private static long? StyleIdOf(CurveElement curve)
    {
        try
        {
            // CurveElement.LineStyle: no <since> tag in the reference (old API); it throws when the curve has no line style.
            return curve.LineStyle is { } style ? RevitElements.ToInt64(style.Id) : null;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return null;
        }
    }

    private static List<LinePatternSegment> DecodeSegments(string encoded)
    {
        var result = new List<LinePatternSegment>();
        foreach (string part in encoded.Split([';'], StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split([':'], 2);
            result.Add(new LinePatternSegment(KindType(pair[0]), double.Parse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture)));
        }

        return result;
    }

    private static string KindName(LinePatternSegmentType type) => type switch
    {
        LinePatternSegmentType.Dash => LineSegmentKinds.Dash,
        LinePatternSegmentType.Space => LineSegmentKinds.Space,
        _ => LineSegmentKinds.Dot,
    };

    private static LinePatternSegmentType KindType(string kind) => kind switch
    {
        LineSegmentKinds.Dash => LinePatternSegmentType.Dash,
        LineSegmentKinds.Space => LinePatternSegmentType.Space,
        _ => LinePatternSegmentType.Dot,
    };

    /// <summary>A line style: its subcategory and its projection graphics style.</summary>
    /// <param name="Category">The subcategory of Lines.</param>
    /// <param name="Style">The projection graphics style.</param>
    public sealed record LineStyle(Category Category, GraphicsStyle Style)
    {
        /// <summary>Gets a value indicating whether Revit always has this style (a built-in category has a negative id).</summary>
        public bool IsBuiltIn => RevitElements.ToInt64(Category.Id) < 0;
    }
}
