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
using BIMproxy.Revit.Naming;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Validates the operations of <c>manage_line_styles</c> against the model without changing it.</summary>
internal sealed class LineStylePlanner
{
    private const double MaxSegmentLengthMetres = 10;

    private readonly Document _document;
    private readonly CategoryCatalog _categories;
    private readonly HashSet<string> _newSubcategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PatternState> _patterns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StyleState> _styles = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<long, int>? _usage;

    private LineStylePlanner(Document document, CategoryCatalog categories)
    {
        _document = document;
        _categories = categories;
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
    public static IReadOnlyList<PlannedOperation> Plan(Document document, ManageLineStylesRequest request, CategoryCatalog categories)
    {
        if (request.Operations is not { Count: > 0 } operations || operations.Count > LineStyleTools.MaxOperations)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'operations' must hold 1 to 200 operations.",
                "Split a larger change into several calls.");
        }

        var planner = new LineStylePlanner(document, categories);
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

    private static void RejectCategoryArguments(int index, string op, LineStyleOperation operation) =>
        RejectUnused(
            index,
            op,
            ("category", operation.Category is not null),
            ("cutWeight", operation.CutWeight is not null),
            ("materialId", operation.MaterialId is not null));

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

    private static int? ParseWeight(int index, string op, int? weight, string argument = "weight")
    {
        if (weight is { } value && (value < LineStyleSupport.MinWeight || value > LineStyleSupport.MaxWeight))
        {
            throw Fail(index, op, "invalid_value", "'" + argument + "' must be a whole number from 1 to 16.", "Pass a line weight number between 1 and 16.");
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
            case LineStyleOperations.UpdateCategoryStyle:
            case LineStyleOperations.CreateSubcategory:
                return PlanCategoryStyle(index, operation);
            default:
                throw Fail(
                    index,
                    op ?? string.Empty,
                    "unknown_operation",
                    "'op' is not supported.",
                    "Use create_pattern, create_style, update_style, delete_style, delete_pattern, update_category_style or create_subcategory.");
        }
    }

    private static bool IsRestorable(Category category) =>
        category.GetGraphicsStyle(GraphicsStyleType.Projection) is not null
        && category.LineColor is { IsValid: true }
        && LineStyleSupport.WeightOf(category) is not null;

    private PlannedOperation PlanCategoryStyle(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        bool create = op == LineStyleOperations.CreateSubcategory;
        RejectUnused(
            index,
            op,
            ("newName", operation.NewName is not null),
            ("segments", operation.Segments is not null),
            ("replaceWith", operation.ReplaceWith is not null),
            ("ifExists", !create && operation.IfExists is not null));
        Category category = ResolveCategory(index, op, operation.Category);
        HexColor? color = ParseColor(index, op, operation.Color);
        int? weight = ParseWeight(index, op, operation.Weight);
        int? cutWeight = ParseWeight(index, op, operation.CutWeight, "cutWeight");
        string? pattern = ResolvePattern(index, op, operation.Pattern);
        if (operation.MaterialId is { } materialId && _document.GetElement(new ElementId(materialId)) is not Material)
        {
            throw Fail(index, op, "not_found", "'materialId' is not a material of the document.", "Call list_materials to find the id.");
        }

        Category target = category;
        bool created = false;
        string name;
        if (create)
        {
            name = ValidName(index, op, operation.Name, "name");
            string ifExists = ParseIfExists(index, op, operation.IfExists);
            Category? existing = FindSubcategory(category, name);
            if (existing is not null || _newSubcategories.Contains(SubcategoryKey(category, name)))
            {
                if (ifExists != LineStyleIfExists.Update || existing is null)
                {
                    throw Fail(index, op, "already_exists", "a subcategory already has this name.", "Choose another name, or pass ifExists: 'update' to change it.");
                }

                target = existing;
            }
            else
            {
                if (!category.CanAddSubcategory)
                {
                    throw Fail(index, op, "not_allowed", "Revit does not allow subcategories in this category.", "Create the subcategory in Revit (Manage > Object Styles).");
                }

                created = true;
                _ = _newSubcategories.Add(SubcategoryKey(category, name));
            }
        }
        else if (string.IsNullOrWhiteSpace(operation.Name))
        {
            name = category.Name;
        }
        else
        {
            name = ValidName(index, op, operation.Name, "name");
            target = FindSubcategory(category, name)
                ?? throw Fail(index, op, "not_found", "the category has no subcategory with this name.", "Call list_line_styles with 'category' to see its object styles.");
        }

        if (color is null && weight is null && cutWeight is null && pattern is null && operation.MaterialId is null && !created)
        {
            throw Fail(index, op, "nothing_to_change", "nothing to change.", "Pass at least one of color, weight, cutWeight, pattern or materialId.");
        }

        if (!created)
        {
            // What an undo could not put back is refused up front.
            if (!IsRestorable(target)
                || (pattern is not null && target.GetLinePatternId(GraphicsStyleType.Projection) == ElementId.InvalidElementId))
            {
                throw Fail(
                    index,
                    op,
                    "not_restorable",
                    "the current style of this category cannot be read in full, or it has no such value, so the change could not be undone.",
                    "Change this style in Revit (Manage > Object Styles), or leave out that value.");
            }
        }

        if (operation.MaterialId is not null && category.CategoryType == CategoryType.Annotation)
        {
            throw Fail(index, op, "not_allowed", "annotation categories have no material.", "Leave out 'materialId'.");
        }

        if (cutWeight is not null && !created && target.GetLineWeight(GraphicsStyleType.Cut) is null)
        {
            throw Fail(index, op, "not_allowed", "this category is not cut, so it has no cut line weight.", "Leave out 'cutWeight'.");
        }

        return new PlannedOperation(index, op, name, created ? Created : Updated)
        {
            Color = color,
            Weight = weight,
            CutWeight = cutWeight,
            Pattern = pattern,
            MaterialId = operation.MaterialId,
            CategoryId = RevitElements.ToInt64(target.Id),
            ParentCategoryId = RevitElements.ToInt64(category.Id),
        };
    }

    private Category ResolveCategory(int index, string op, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw Fail(index, op, "invalid_value", "'category' is required.", "Pass a category such as 'OST_Walls' or 'Walls'.");
        }

        BuiltInCategory builtIn;
        try
        {
            builtIn = _categories.ResolveOrThrow(name!.Trim());
        }
        catch (BimproxyException ex)
        {
            throw Fail(index, op, "not_found", ex.Message, ex.Hint ?? "Pass a category such as 'OST_Walls'.");
        }

        if (builtIn == BuiltInCategory.OST_Lines)
        {
            throw Fail(index, op, "not_allowed", "Lines are styled with the line style operations.", "Use create_style or update_style.");
        }

        Category? category = Category.GetCategory(_document, builtIn);
        if (category is null || category.CategoryType is not (CategoryType.Model or CategoryType.Annotation))
        {
            throw Fail(index, op, "not_allowed", "only model and annotation categories have object styles.", "Pick a category listed in Manage > Object Styles.");
        }

        return category;
    }

    private static Category? FindSubcategory(Category category, string name)
    {
        foreach (Category sub in category.SubCategories)
        {
            if (string.Equals(sub.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return sub;
            }
        }

        return null;
    }

    private static string SubcategoryKey(Category category, string name) => RevitElements.ToInt64(category.Id).ToString(CultureInfo.InvariantCulture) + "|" + name;

    private PlannedOperation PlanCreatePattern(int index, LineStyleOperation operation)
    {
        string op = operation.Op;
        RejectCategoryArguments(index, op, operation);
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
        RejectCategoryArguments(index, op, operation);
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
        RejectCategoryArguments(index, op, operation);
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
        RejectCategoryArguments(index, op, operation);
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
        RejectCategoryArguments(index, op, operation);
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

        /// <summary>Gets the cut line weight (category operations).</summary>
        public int? CutWeight { get; init; }

        /// <summary>Gets the material id (category operations).</summary>
        public long? MaterialId { get; init; }

        /// <summary>Gets the id of the category or subcategory to change (category operations).</summary>
        public long CategoryId { get; init; }

        /// <summary>Gets the id of the category a subcategory is created in (create_subcategory).</summary>
        public long ParentCategoryId { get; init; }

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
