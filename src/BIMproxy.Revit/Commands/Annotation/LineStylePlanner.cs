// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>
/// Validates the operations of <c>manage_line_styles</c> against the model without changing it. It plays the whole request on a
/// virtual copy of the line styles and line patterns, so an operation may use what an earlier operation of the same request
/// creates, renames or deletes. The first failing operation raises an error that names its index.
/// </summary>
internal sealed class LineStylePlanner
{
    private const double MaxSegmentLengthMetres = 10;

    private readonly Document _document;
    private readonly Dictionary<string, PatternState> _patterns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StyleState> _styles = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<long, int>? _usage;

    private LineStylePlanner(Document document)
    {
        _document = document;
        foreach (LinePatternElement pattern in LineStyleSupport.ReadPatterns(document))
        {
            _patterns[pattern.Name] = new PatternState(pattern.Name);
        }

        foreach (LineStyleSupport.LineStyle style in LineStyleSupport.ReadStyles(document))
        {
            ElementId patternId = style.Category.GetLinePatternId(GraphicsStyleType.Projection);
            _styles[style.Category.Name] = new StyleState(
                style.Category.Name,
                RevitElements.ToInt64(style.Style.Id),
                style.IsBuiltIn,
                LineStyleSupport.PatternName(document, patternId))
            {
                // A value Revit does not store cannot be captured, so it could not be restored by an undo.
                ColorRestorable = style.Category.LineColor is { IsValid: true },
                WeightRestorable = LineStyleSupport.WeightOf(style.Category) is not null,
                PatternRestorable = patternId is not null && patternId != ElementId.InvalidElementId,
            };
        }
    }

    /// <summary>Validates a request.</summary>
    /// <param name="document">Document.</param>
    /// <param name="request">The request.</param>
    /// <returns>One planned operation per request operation.</returns>
    public static IReadOnlyList<PlannedOperation> Plan(Document document, ManageLineStylesRequest request)
    {
        if (request.Operations is not { Count: > 0 } operations || operations.Count > LineStyleTools.MaxOperations)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'operations' must hold 1 to 200 operations.",
                "Split a larger change into several calls.");
        }

        var planner = new LineStylePlanner(document);
        var planned = new List<PlannedOperation>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            planned.Add(planner.PlanOne(i, operations[i]));
        }

        return planned;
    }

    private static BimproxyException Fail(int index, string op, string reason, string message, string hint) =>
        new(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): {2}", index, op, message),
            hint + " Nothing was changed.",
            ErrorDetails.Technical(
                ("operationIndex", index.ToString(CultureInfo.InvariantCulture)),
                ("reason", reason)));

    private static string ValidName(int index, string op, string? name, string argument)
    {
        if (string.IsNullOrWhiteSpace(name) || !NamingUtils.IsValidName(name!.Trim()))
        {
            throw Fail(
                index,
                op,
                "invalid_name",
                "'" + argument + "' is missing, empty or contains characters prohibited by Revit.",
                "Give a name without the characters \\ : { } [ ] | ; < > ? ` ~.");
        }

        return name.Trim();
    }

    private static void RejectUnused(int index, string op, params (string Argument, bool Present)[] arguments)
    {
        string? first = arguments.FirstOrDefault(a => a.Present).Argument;
        if (first is not null)
        {
            throw Fail(index, op, "unused_argument", "'" + first + "' does not apply to this operation.", "Remove it, or use the operation it belongs to.");
        }
    }

    private static string ParseIfExists(int index, string op, string? ifExists)
    {
        if (ifExists is null || string.Equals(ifExists, LineStyleIfExists.Error, StringComparison.Ordinal))
        {
            return LineStyleIfExists.Error;
        }

        if (string.Equals(ifExists, LineStyleIfExists.Update, StringComparison.Ordinal))
        {
            return LineStyleIfExists.Update;
        }

        throw Fail(index, op, "invalid_value", "'ifExists' must be 'error' or 'update'.", "Use 'error' (default) or 'update'.");
    }

    private static HexColor? ParseColor(int index, string op, string? color)
    {
        if (color is null)
        {
            return null;
        }

        try
        {
            return HexColor.Parse(color, "color");
        }
        catch (BimproxyException ex)
        {
            throw Fail(index, op, "invalid_value", ex.Message, ex.Hint ?? "Pass a colour such as '#FF0000'.");
        }
    }

    private static int? ParseWeight(int index, string op, int? weight)
    {
        if (weight is { } value && (value < LineStyleSupport.MinWeight || value > LineStyleSupport.MaxWeight))
        {
            throw Fail(index, op, "invalid_value", "'weight' must be a whole number from 1 to 16.", "Pass a line weight number between 1 and 16.");
        }

        return weight;
    }

    private static (List<string> Kinds, List<double> Lengths) ParseSegments(int index, string op, IReadOnlyList<LineSegmentSpec>? segments)
    {
        if (segments is not { Count: >= 2 } || segments.Count > LineStyleTools.MaxSegments)
        {
            throw Fail(index, op, "invalid_segments", "'segments' must hold 2 to 64 segments.", "Give a mark ('dash' or 'dot') followed by a 'space', repeated.");
        }

        if (segments.Count % 2 != 0)
        {
            throw Fail(index, op, "invalid_segments", "'segments' must end with a space: marks and spaces alternate.", "Add a 'space' segment at the end.");
        }

        var kinds = new List<string>(segments.Count);
        var lengths = new List<double>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
        {
            LineSegmentSpec segment = segments[i];
            bool expectSpace = i % 2 == 1;
            bool isSpace = segment.Kind == LineSegmentKinds.Space;
            if (segment.Kind is not (LineSegmentKinds.Dash or LineSegmentKinds.Space or LineSegmentKinds.Dot) || isSpace != expectSpace)
            {
                throw Fail(
                    index,
                    op,
                    "invalid_segments",
                    string.Format(CultureInfo.InvariantCulture, "segment {0} must be {1}.", i, expectSpace ? "a 'space'" : "a 'dash' or a 'dot'"),
                    "Marks ('dash' or 'dot') and 'space' segments alternate, starting with a mark.");
            }

            double length = 0;
            if (segment.Kind != LineSegmentKinds.Dot)
            {
                if (segment.Length is not { } value || double.IsNaN(value) || value <= 0 || value > MaxSegmentLengthMetres)
                {
                    throw Fail(
                        index,
                        op,
                        "invalid_segments",
                        string.Format(CultureInfo.InvariantCulture, "segment {0} needs a 'length' above 0 and at most 10 metres.", i),
                        "Pass the length in metres, for example 0.003 for 3 mm.");
                }

                length = value;
            }

            kinds.Add(segment.Kind);
            lengths.Add(length);
        }

        return (kinds, lengths);
    }

    private string? ResolvePattern(int index, string op, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }

        string name = pattern!.Trim();
        if (string.Equals(name, LineStyleSupport.SolidName, StringComparison.OrdinalIgnoreCase))
        {
            return LineStyleSupport.SolidName;
        }

        if (_patterns.TryGetValue(name, out PatternState? known))
        {
            return known.Name;
        }

        throw Fail(
            index,
            op,
            "not_found",
            "'pattern' does not name a line pattern.",
            "Use 'Solid', a pattern from list_line_styles with includePatterns, or create it first with create_pattern.");
    }

    private static void RequireRestorable(int index, string op, StyleState style, HexColor? color, int? weight, string? pattern)
    {
        string? what = color is not null && !style.ColorRestorable ? "colour"
            : weight is not null && !style.WeightRestorable ? "line weight"
            : pattern is not null && !style.PatternRestorable ? "line pattern"
            : null;
        if (what is not null)
        {
            throw Fail(
                index,
                op,
                "not_restorable",
                "the current " + what + " of this style cannot be read, so the change could not be undone.",
                "Change this style in Revit (Manage > Object Styles), or leave out that value.");
        }
    }

    private int UsageOf(StyleState style)
    {
        _usage ??= LineStyleSupport.CountUsage(_document);
        int own = style.StyleId is { } id && _usage.TryGetValue(id, out int count) ? count : 0;
        return own + style.Moved;
    }

    private PlannedOperation PlanOne(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        switch (op)
        {
            case LineStyleOperations.CreatePattern:
                return PlanCreatePattern(index, operation);
            case LineStyleOperations.CreateStyle:
                return PlanCreateStyle(index, operation);
            case LineStyleOperations.UpdateStyle:
                return PlanUpdateStyle(index, operation);
            case LineStyleOperations.DeleteStyle:
                return PlanDeleteStyle(index, operation);
            case LineStyleOperations.DeletePattern:
                return PlanDeletePattern(index, operation);
            default:
                throw Fail(index, op ?? string.Empty, "unknown_operation", "'op' is not supported.", "Use create_pattern, create_style, update_style, delete_style or delete_pattern.");
        }
    }

    private PlannedOperation PlanCreatePattern(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        RejectUnused(
            index,
            op,
            ("newName", operation.NewName is not null),
            ("color", operation.Color is not null),
            ("weight", operation.Weight is not null),
            ("pattern", operation.Pattern is not null),
            ("replaceWith", operation.ReplaceWith is not null));
        string name = ValidName(index, op, operation.Name, "name");
        string ifExists = ParseIfExists(index, op, operation.IfExists);
        (List<string> kinds, List<double> lengths) = ParseSegments(index, op, operation.Segments);

        if (string.Equals(name, LineStyleSupport.SolidName, StringComparison.OrdinalIgnoreCase))
        {
            throw Fail(index, op, "not_allowed", "'Solid' is the built-in solid pattern.", "Choose another name.");
        }

        bool exists = _patterns.ContainsKey(name);
        if (exists && ifExists != LineStyleIfExists.Update)
        {
            throw Fail(index, op, "already_exists", "a line pattern already has this name.", "Choose another name, or pass ifExists: 'update' to replace its segments.");
        }

        string canonical = exists ? _patterns[name].Name : name;
        _patterns[canonical] = new PatternState(canonical);
        return new PlannedOperation(index, op, canonical, exists ? Updated : Created) { Kinds = kinds, Lengths = lengths };
    }

    private PlannedOperation PlanCreateStyle(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        RejectUnused(
            index,
            op,
            ("newName", operation.NewName is not null),
            ("segments", operation.Segments is not null),
            ("replaceWith", operation.ReplaceWith is not null));
        string name = ValidName(index, op, operation.Name, "name");
        string ifExists = ParseIfExists(index, op, operation.IfExists);
        HexColor? color = ParseColor(index, op, operation.Color);
        int? weight = ParseWeight(index, op, operation.Weight);
        string? pattern = ResolvePattern(index, op, operation.Pattern);

        if (_styles.TryGetValue(name, out StyleState? existing))
        {
            if (ifExists != LineStyleIfExists.Update)
            {
                throw Fail(index, op, "already_exists", "a line style already has this name.", "Choose another name, or pass ifExists: 'update' to change it.");
            }

            RequireRestorable(index, op, existing, color, weight, pattern);
            existing.Pattern = pattern ?? existing.Pattern;
            return new PlannedOperation(index, op, existing.Name, Updated) { Color = color, Weight = weight, Pattern = pattern };
        }

        // Category.CanAddSubcategory: no <since> tag in the reference (old API).
        if (!LineStyleSupport.GetLinesCategory(_document).CanAddSubcategory)
        {
            throw Fail(index, op, "not_allowed", "Revit does not allow new line styles in this document.", "Create the style in Revit (Manage > Object Styles).");
        }

        _styles[name] = new StyleState(name, null, false, pattern);
        return new PlannedOperation(index, op, name, Created) { Color = color, Weight = weight, Pattern = pattern };
    }

    private PlannedOperation PlanUpdateStyle(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        RejectUnused(index, op, ("segments", operation.Segments is not null), ("replaceWith", operation.ReplaceWith is not null), ("ifExists", operation.IfExists is not null));
        string name = ValidName(index, op, operation.Name, "name");
        if (!_styles.TryGetValue(name, out StyleState? style))
        {
            throw Fail(index, op, "not_found", "no line style has this name.", "Call list_line_styles to see the line styles.");
        }

        HexColor? color = ParseColor(index, op, operation.Color);
        int? weight = ParseWeight(index, op, operation.Weight);
        string? pattern = ResolvePattern(index, op, operation.Pattern);
        string? newName = operation.NewName is null ? null : ValidName(index, op, operation.NewName, "newName");
        if (newName is null && color is null && weight is null && pattern is null)
        {
            throw Fail(index, op, "nothing_to_change", "nothing to change.", "Pass at least one of newName, color, weight or pattern.");
        }

        RequireRestorable(index, op, style, color, weight, pattern);
        string current = style.Name;
        if (newName is not null && !string.Equals(newName, current, StringComparison.Ordinal))
        {
            if (style.IsBuiltIn)
            {
                throw Fail(index, op, "not_allowed", "a built-in line style cannot be renamed.", "Change its color, weight or pattern instead, or create a new style.");
            }

            if (_styles.ContainsKey(newName) && !string.Equals(newName, current, StringComparison.OrdinalIgnoreCase))
            {
                throw Fail(index, op, "already_exists", "a line style already has the new name.", "Choose another 'newName'.");
            }

            _ = _styles.Remove(current);
            style.Name = newName;
            _styles[newName] = style;
        }

        style.Pattern = pattern ?? style.Pattern;
        return new PlannedOperation(index, op, current, Updated) { NewName = newName, Color = color, Weight = weight, Pattern = pattern };
    }

    private PlannedOperation PlanDeleteStyle(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        RejectUnused(
            index,
            op,
            ("newName", operation.NewName is not null),
            ("color", operation.Color is not null),
            ("weight", operation.Weight is not null),
            ("pattern", operation.Pattern is not null),
            ("segments", operation.Segments is not null),
            ("ifExists", operation.IfExists is not null));
        string name = ValidName(index, op, operation.Name, "name");
        if (!_styles.TryGetValue(name, out StyleState? style))
        {
            throw Fail(index, op, "not_found", "no line style has this name.", "Call list_line_styles to see the line styles.");
        }

        if (style.IsBuiltIn)
        {
            throw Fail(index, op, "not_allowed", "a built-in line style cannot be deleted.", "Only line styles created in the project can be deleted.");
        }

        int usage = UsageOf(style);
        string? replaceWith = operation.ReplaceWith is null ? null : ValidName(index, op, operation.ReplaceWith, "replaceWith");
        StyleState? replacement = null;
        if (replaceWith is not null)
        {
            if (string.Equals(replaceWith, name, StringComparison.OrdinalIgnoreCase) || !_styles.TryGetValue(replaceWith, out replacement))
            {
                throw Fail(index, op, "not_found", "'replaceWith' must name another existing line style.", "Call list_line_styles to see the line styles.");
            }
        }

        if (usage > 0 && replacement is null)
        {
            throw Fail(
                index,
                op,
                "in_use",
                string.Format(CultureInfo.InvariantCulture, "the line style is used by {0} curve element(s).", usage),
                string.Format(CultureInfo.InvariantCulture, "Pass 'replaceWith' (another line style) to move those {0} curve(s) first.", usage));
        }

        if (replacement is not null)
        {
            replacement.Moved += usage;
        }

        _ = _styles.Remove(name);
        return new PlannedOperation(index, op, style.Name, Deleted) { ReplaceWith = replacement?.Name, MovedCurves = replacement is null ? 0 : usage };
    }

    private PlannedOperation PlanDeletePattern(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        RejectUnused(
            index,
            op,
            ("newName", operation.NewName is not null),
            ("color", operation.Color is not null),
            ("weight", operation.Weight is not null),
            ("pattern", operation.Pattern is not null),
            ("segments", operation.Segments is not null),
            ("ifExists", operation.IfExists is not null),
            ("replaceWith", operation.ReplaceWith is not null));
        string name = ValidName(index, op, operation.Name, "name");
        if (string.Equals(name, LineStyleSupport.SolidName, StringComparison.OrdinalIgnoreCase))
        {
            throw Fail(index, op, "not_allowed", "'Solid' is the built-in solid pattern and cannot be deleted.", "Only line patterns created in the project can be deleted.");
        }

        if (!_patterns.TryGetValue(name, out PatternState? patternState))
        {
            throw Fail(index, op, "not_found", "no line pattern has this name.", "Call list_line_styles with includePatterns to see the line patterns.");
        }

        List<string> users = [.. _styles.Where(pair => string.Equals(pair.Value.Pattern, name, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key).OrderBy(n => n, StringComparer.Ordinal)];
        if (users.Count > 0)
        {
            string listed = string.Join(", ", users.Take(10).Select(u => "'" + u + "'")) + (users.Count > 10 ? ", ..." : string.Empty);
            throw Fail(
                index,
                op,
                "in_use",
                string.Format(CultureInfo.InvariantCulture, "{0} line style(s) still use this pattern.", users.Count),
                "Change the pattern of these styles first (update_style): " + listed + ".");
        }

        _ = _patterns.Remove(name);
        return new PlannedOperation(index, op, patternState.Name, Deleted);
    }

    /// <summary>Outcome of a created pattern or style.</summary>
    public const string Created = "created";

    /// <summary>Outcome of a changed pattern or style.</summary>
    public const string Updated = "updated";

    /// <summary>Outcome of a deleted pattern or style.</summary>
    public const string Deleted = "deleted";

    /// <summary>One validated operation, with the values ready to apply.</summary>
    /// <param name="Index">Zero-based index in the request.</param>
    /// <param name="Op">The operation.</param>
    /// <param name="Name">Name of the pattern or style (trimmed).</param>
    /// <param name="Outcome">'created', 'updated' or 'deleted'.</param>
    public sealed record PlannedOperation(int Index, string Op, string Name, string Outcome)
    {
        /// <summary>Gets the segment kinds (create_pattern).</summary>
        public IReadOnlyList<string>? Kinds { get; init; }

        /// <summary>Gets the segment lengths in metres (create_pattern).</summary>
        public IReadOnlyList<double>? Lengths { get; init; }

        /// <summary>Gets the new name (update_style).</summary>
        public string? NewName { get; init; }

        /// <summary>Gets the colour.</summary>
        public HexColor? Color { get; init; }

        /// <summary>Gets the weight.</summary>
        public int? Weight { get; init; }

        /// <summary>Gets the pattern name ('Solid' or an existing or planned pattern).</summary>
        public string? Pattern { get; init; }

        /// <summary>Gets the style that takes over the curves (delete_style).</summary>
        public string? ReplaceWith { get; init; }

        /// <summary>Gets the number of curves moved to the replacement style (delete_style).</summary>
        public int MovedCurves { get; init; }
    }

    private sealed class PatternState(string name)
    {
        public string Name { get; } = name;
    }

    private sealed class StyleState(string name, long? styleId, bool isBuiltIn, string? pattern)
    {
        public string Name { get; set; } = name;

        public bool ColorRestorable { get; init; } = true;

        public bool WeightRestorable { get; init; } = true;

        public bool PatternRestorable { get; init; } = true;

        public long? StyleId { get; } = styleId;

        public bool IsBuiltIn { get; } = isBuiltIn;

        public string? Pattern { get; set; } = pattern;

        public int Moved { get; set; }
    }
}
