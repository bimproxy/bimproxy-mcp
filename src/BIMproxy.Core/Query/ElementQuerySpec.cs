// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Query;

/// <summary>Spatial test mode for a validated bounding box filter.</summary>
public enum QueryBoundingBoxMode
{
    /// <summary>Element bounding box intersects the search box.</summary>
    Intersects = 0,

    /// <summary>Element bounding box lies strictly inside the search box.</summary>
    Inside = 1,
}

/// <summary>Typed comparison operator for parameter filters.</summary>
public enum QueryOperator
{
    /// <summary>Equal.</summary>
    Eq = 0,

    /// <summary>Not equal.</summary>
    Ne = 1,

    /// <summary>Less than.</summary>
    Lt = 2,

    /// <summary>Less than or equal to.</summary>
    Le = 3,

    /// <summary>Greater than.</summary>
    Gt = 4,

    /// <summary>Greater than or equal to.</summary>
    Ge = 5,

    /// <summary>Substring contains (string only, case-insensitive).</summary>
    Contains = 6,

    /// <summary>Prefix match (string only, case-insensitive).</summary>
    StartsWith = 7,

    /// <summary>Parameter has a value.</summary>
    HasValue = 8,

    /// <summary>Parameter has no value.</summary>
    HasNoValue = 9,
}

/// <summary>JSON value kind carried by a <see cref="QueryFilterValue"/>.</summary>
public enum QueryFilterValueKind
{
    /// <summary>No value (used for <see cref="QueryOperator.HasValue"/> and <see cref="QueryOperator.HasNoValue"/>).</summary>
    None = 0,

    /// <summary>Text string.</summary>
    Text = 1,

    /// <summary>Exact 64-bit integer number.</summary>
    WholeNumber = 2,

    /// <summary>Finite double-precision floating-point number.</summary>
    RealNumber = 3,

    /// <summary>Boolean (convertible to 0/1 for Yes/No integer parameters).</summary>
    Boolean = 4,
}

/// <summary>Parsed comparison value of a parameter filter.</summary>
public readonly struct QueryFilterValue : IEquatable<QueryFilterValue>
{
    private readonly string? _text;
    private readonly long _integer;
    private readonly double _number;
    private readonly bool _boolean;

    private QueryFilterValue(QueryFilterValueKind kind, string? text, long integer, double number, bool boolean)
    {
        Kind = kind;
        _text = text;
        _integer = integer;
        _number = number;
        _boolean = boolean;
    }

    /// <summary>Gets the parsed JSON value kind.</summary>
    public QueryFilterValueKind Kind { get; }

    /// <summary>Gets an empty value (for <c>hasValue</c> / <c>hasNoValue</c>).</summary>
    public static QueryFilterValue None => default;

    /// <summary>Creates a text filter value.</summary>
    /// <param name="text">Text value.</param>
    /// <returns>A text value.</returns>
    public static QueryFilterValue FromText(string text) => new(QueryFilterValueKind.Text, text ?? string.Empty, 0, 0, false);

    /// <summary>Creates an integer filter value.</summary>
    /// <param name="value">64-bit integer value.</param>
    /// <returns>An integer value.</returns>
    public static QueryFilterValue FromWholeNumber(long value) => new(QueryFilterValueKind.WholeNumber, null, value, value, false);

    /// <summary>Creates a floating-point filter value.</summary>
    /// <param name="value">Finite double value.</param>
    /// <returns>A floating-point value.</returns>
    public static QueryFilterValue FromRealNumber(double value) => new(QueryFilterValueKind.RealNumber, null, 0, value, false);

    /// <summary>Creates a boolean filter value.</summary>
    /// <param name="value">Boolean value.</param>
    /// <returns>A boolean value.</returns>
    public static QueryFilterValue FromBoolean(bool value) => new(QueryFilterValueKind.Boolean, null, value ? 1 : 0, value ? 1.0 : 0.0, value);

    /// <summary>Attempts to read the value as a string.</summary>
    /// <param name="value">The text value when true.</param>
    /// <returns>True when this value is a string.</returns>
    public bool TryAsString(out string value)
    {
        if (Kind == QueryFilterValueKind.Text)
        {
            value = _text ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    /// <summary>Attempts to read the value as a 32-bit integer (accepts whole numbers in Int32 range and booleans as 0/1).</summary>
    /// <param name="value">The integer value when true.</param>
    /// <returns>True when convertible without precision loss.</returns>
    public bool TryAsInt32(out int value)
    {
        if (Kind == QueryFilterValueKind.WholeNumber && _integer >= int.MinValue && _integer <= int.MaxValue)
        {
            value = (int)_integer;
            return true;
        }

        if (Kind == QueryFilterValueKind.Boolean)
        {
            value = _boolean ? 1 : 0;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>Attempts to read the value as a 64-bit integer (for ElementId parameters).</summary>
    /// <param name="value">The 64-bit integer when true.</param>
    /// <returns>True when this value is a whole number.</returns>
    public bool TryAsInt64(out long value)
    {
        if (Kind == QueryFilterValueKind.WholeNumber)
        {
            value = _integer;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>Attempts to read the value as a finite double (accepts whole numbers and real numbers).</summary>
    /// <param name="value">The double value when true.</param>
    /// <returns>True when numeric and finite.</returns>
    public bool TryAsDouble(out double value)
    {
        if (Kind == QueryFilterValueKind.WholeNumber)
        {
            value = _integer;
            return true;
        }

        if (Kind == QueryFilterValueKind.RealNumber && !double.IsNaN(_number) && !double.IsInfinity(_number))
        {
            value = _number;
            return true;
        }

        value = 0;
        return false;
    }

    /// <inheritdoc />
    public bool Equals(QueryFilterValue other) => Kind == other.Kind && Kind switch
    {
        QueryFilterValueKind.None => true,
        QueryFilterValueKind.Text => string.Equals(_text, other._text, StringComparison.Ordinal),
        QueryFilterValueKind.WholeNumber => _integer == other._integer,
        QueryFilterValueKind.RealNumber => _number.Equals(other._number),
        QueryFilterValueKind.Boolean => _boolean == other._boolean,
        _ => false,
    };

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is QueryFilterValue other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Kind switch
    {
        QueryFilterValueKind.Text => StringComparer.Ordinal.GetHashCode(_text ?? string.Empty),
        QueryFilterValueKind.WholeNumber => _integer.GetHashCode(),
        QueryFilterValueKind.RealNumber => _number.GetHashCode(),
        QueryFilterValueKind.Boolean => _boolean.GetHashCode(),
        _ => 0,
    };

    /// <summary>Equality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when equal.</returns>
    public static bool operator ==(QueryFilterValue left, QueryFilterValue right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when different.</returns>
    public static bool operator !=(QueryFilterValue left, QueryFilterValue right) => !left.Equals(right);
}

/// <summary>Validated 3D bounding box filter in project coordinates (metres).</summary>
/// <param name="MinX">Minimum X in metres.</param>
/// <param name="MinY">Minimum Y in metres.</param>
/// <param name="MinZ">Minimum Z in metres.</param>
/// <param name="MaxX">Maximum X in metres.</param>
/// <param name="MaxY">Maximum Y in metres.</param>
/// <param name="MaxZ">Maximum Z in metres.</param>
/// <param name="Mode">Spatial test mode.</param>
public sealed record ValidatedBoundingBox(
    double MinX,
    double MinY,
    double MinZ,
    double MaxX,
    double MaxY,
    double MaxZ,
    QueryBoundingBoxMode Mode);

/// <summary>Validated parameter filter predicate prior to Revit parameter lookup.</summary>
/// <param name="RawParameter">Trimmed parameter identifier or display name.</param>
/// <param name="Op">Validated operator.</param>
/// <param name="Value">Parsed comparison value.</param>
public sealed record ValidatedParameterFilter(
    string RawParameter,
    QueryOperator Op,
    QueryFilterValue Value);

/// <summary>Validated set of fields and parameter queries to project for each matching element.</summary>
/// <param name="IncludeName">Include element name.</param>
/// <param name="IncludeCategory">Include category reference.</param>
/// <param name="IncludeType">Include element type summary.</param>
/// <param name="IncludeLevel">Include associated level reference.</param>
/// <param name="IncludeBoundingBox">Include 3D bounding box in project metres.</param>
/// <param name="IncludeLocation">Include element location in project metres.</param>
/// <param name="IncludeUniqueId">Include the UniqueId on the element reference.</param>
/// <param name="ParameterQueries">Additional parameter ids/GUIDs/display names to read per element.</param>
public sealed record ValidatedFieldSelection(
    bool IncludeName,
    bool IncludeCategory,
    bool IncludeType,
    bool IncludeLevel,
    bool IncludeBoundingBox,
    bool IncludeLocation,
    bool IncludeUniqueId,
    IReadOnlyList<string> ParameterQueries);

/// <summary>Pure validated representation of a <see cref="QueryElementsRequest"/> ready for Revit execution.</summary>
/// <param name="Page">Validated keyset window.</param>
/// <param name="Categories">Optional category ids/names to resolve in Revit.</param>
/// <param name="Classes">Optional resolved allow-list element classes.</param>
/// <param name="FamilyName">Optional trimmed exact family name filter.</param>
/// <param name="TypeName">Optional trimmed exact type name filter.</param>
/// <param name="LevelId">Optional positive 64-bit Level id.</param>
/// <param name="ViewId">Optional positive 64-bit View id.</param>
/// <param name="BoundingBox">Optional validated bounding box in project metres.</param>
/// <param name="ParameterFilters">Validated parameter filters.</param>
/// <param name="IncludeTypes">Whether to include ElementType elements.</param>
/// <param name="Fields">Validated field selection.</param>
public sealed record ValidatedElementQuery(
    QueryPageWindow Page,
    IReadOnlyList<string> Categories,
    IReadOnlyList<ElementClassDefinition> Classes,
    string? FamilyName,
    string? TypeName,
    long? LevelId,
    long? ViewId,
    ValidatedBoundingBox? BoundingBox,
    IReadOnlyList<ValidatedParameterFilter> ParameterFilters,
    bool IncludeTypes,
    ValidatedFieldSelection Fields);

/// <summary>
/// Pure validator for <see cref="QueryElementsRequest"/>: validates paging, allow-list classes, bounding box,
/// operator syntax, invalid filter combinations, and built-in field names before touching the Revit API.
/// </summary>
public static class ElementQueryValidator
{
    private static readonly IReadOnlyDictionary<string, string> EmptyLabels =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly NameResolver<QueryOperator> OperatorResolver = new(
    [
        new(QueryOperator.Eq, QueryOperators.Eq, EmptyLabels),
        new(QueryOperator.Ne, QueryOperators.Ne, EmptyLabels),
        new(QueryOperator.Lt, QueryOperators.Lt, EmptyLabels),
        new(QueryOperator.Le, QueryOperators.Le, EmptyLabels),
        new(QueryOperator.Gt, QueryOperators.Gt, EmptyLabels),
        new(QueryOperator.Ge, QueryOperators.Ge, EmptyLabels),
        new(QueryOperator.Contains, QueryOperators.Contains, EmptyLabels),
        new(QueryOperator.StartsWith, QueryOperators.StartsWith, EmptyLabels),
        new(QueryOperator.HasValue, QueryOperators.HasValue, EmptyLabels),
        new(QueryOperator.HasNoValue, QueryOperators.HasNoValue, EmptyLabels),
    ]);

    /// <summary>Built-in field names accepted in <see cref="QueryElementsRequest.Fields"/>.</summary>
    public static IReadOnlyList<string> BuiltInFieldNames { get; } =
    [
        QueryFields.Name,
        QueryFields.Category,
        QueryFields.Type,
        QueryFields.Level,
        QueryFields.BoundingBox,
        QueryFields.Location,
        QueryFields.UniqueId,
    ];

    /// <summary>Validates <paramref name="request"/> and returns a pure <see cref="ValidatedElementQuery"/>.</summary>
    /// <param name="request">Raw MCP request.</param>
    /// <param name="limits">Configured limits.</param>
    /// <returns>The validated query specification.</returns>
    /// <exception cref="BimproxyException">When any argument or combination is invalid.</exception>
    public static ValidatedElementQuery Validate(QueryElementsRequest request, BimproxyLimits limits)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (limits is null)
        {
            throw new ArgumentNullException(nameof(limits));
        }

        QueryPageWindow page = QueryCursor.GetWindow(request, limits);
        IReadOnlyList<string> categories = ValidateCategories(request.Categories);
        IReadOnlyList<ElementClassDefinition> classes = ValidateClasses(request.Classes, request.IncludeTypes);
        string? familyName = ValidateOptionalNonEmpty(request.FamilyName, "familyName");
        string? typeName = ValidateOptionalNonEmpty(request.TypeName, "typeName");
        long? levelId = ValidatePositiveId(request.LevelId, "levelId");
        long? viewId = ValidatePositiveId(request.ViewId, "viewId");

        if (viewId.HasValue && request.IncludeTypes)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' cannot be combined with 'includeTypes: true'.",
                "Omit 'viewId' when querying element types, or set 'includeTypes' to false to query elements visible in the view.");
        }

        ValidatedBoundingBox? boundingBox = ValidateBoundingBox(request.BoundingBox);
        IReadOnlyList<ValidatedParameterFilter> parameterFilters = ValidateParameterFilters(request.ParameterFilters);
        ValidatedFieldSelection fields = ValidateFields(request.Fields);

        return new ValidatedElementQuery(
            page,
            categories,
            classes,
            familyName,
            typeName,
            levelId,
            viewId,
            boundingBox,
            parameterFilters,
            request.IncludeTypes,
            fields);
    }

    private static IReadOnlyList<string> ValidateCategories(IReadOnlyList<string>? categories)
    {
        if (categories is null)
        {
            return Array.Empty<string>();
        }

        if (categories.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'categories' cannot be empty when provided.",
                "Pass at least one category id or display name (e.g. 'OST_Walls'), or omit 'categories' to search all categories.");
        }

        var result = new List<string>(categories.Count);
        for (int i = 0; i < categories.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(categories[i]))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'categories' cannot contain empty entries.",
                    "Provide valid category ids or names (e.g. 'OST_Walls', 'Walls', 'Murs').");
            }

            result.Add(categories[i].Trim());
        }

        return result;
    }

    private static IReadOnlyList<ElementClassDefinition> ValidateClasses(IReadOnlyList<string>? classes, bool includeTypes)
    {
        if (classes is null)
        {
            return Array.Empty<ElementClassDefinition>();
        }

        if (classes.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'classes' cannot be empty when provided.",
                "Pass at least one allowed class name (e.g. 'Wall', 'FamilyInstance'), or omit 'classes' to match all classes.");
        }

        var result = new List<ElementClassDefinition>(classes.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < classes.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(classes[i]))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'classes' cannot contain empty entries.",
                    "Provide allowed Revit class names such as 'Wall', 'Floor', 'FamilyInstance', 'Level', 'Grid', 'View', or 'Room'.");
            }

            ElementClassDefinition resolved = AllowedElementClasses.ResolveOrThrow(classes[i].Trim());
            if (resolved.IsElementTypeClass && !includeTypes)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Element type classes require 'includeTypes: true'.",
                    "Set 'includeTypes' to true when filtering by ElementType classes (ElementType, FamilySymbol, WallType, FloorType).",
                    ErrorDetails.Technical(("class", resolved.Name)));
            }

            if (seen.Add(resolved.Name))
            {
                result.Add(resolved);
            }
        }

        return result;
    }

    private static string? ValidateOptionalNonEmpty(string? value, string fieldName)
    {
        if (value is null)
        {
            return null;
        }

        string trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                $"'{fieldName}' cannot be empty or whitespace when provided.",
                $"Provide a non-empty value for '{fieldName}' or omit it.");
        }

        return trimmed;
    }

    private static long? ValidatePositiveId(long? id, string fieldName)
    {
        if (!id.HasValue)
        {
            return null;
        }

        if (id.Value <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                $"'{fieldName}' must be a positive 64-bit ElementId.",
                $"Pass a valid ElementId returned by a list tool (such as 'list_levels' or 'list_views') for '{fieldName}'.",
                ErrorDetails.Technical((fieldName, id.Value.ToString(CultureInfo.InvariantCulture))));
        }

        return id.Value;
    }

    private static ValidatedBoundingBox? ValidateBoundingBox(QueryBoundingBox? box)
    {
        if (box is null)
        {
            return null;
        }

        ValidatePoint(box.Min, "boundingBox.min");
        ValidatePoint(box.Max, "boundingBox.max");

        for (int axis = 0; axis < 3; axis++)
        {
            if (box.Min[axis] > box.Max[axis])
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'boundingBox.min' coordinates must be less than or equal to 'boundingBox.max' on every axis (X, Y, Z).",
                    "Ensure min[0] <= max[0], min[1] <= max[1], and min[2] <= max[2] in metres (project coordinates).");
            }
        }

        QueryBoundingBoxMode mode = QueryBoundingBoxMode.Intersects;
        if (box.Mode is not null)
        {
            string trimmedMode = box.Mode.Trim();
            if (string.Equals(trimmedMode, BoundingBoxModes.Intersects, StringComparison.OrdinalIgnoreCase))
            {
                mode = QueryBoundingBoxMode.Intersects;
            }
            else if (string.Equals(trimmedMode, BoundingBoxModes.Inside, StringComparison.OrdinalIgnoreCase))
            {
                mode = QueryBoundingBoxMode.Inside;
            }
            else
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Invalid 'boundingBox.mode' value.",
                    "Use 'intersects' or 'inside', or omit 'boundingBox.mode' to default to 'intersects'.",
                    ErrorDetails.Technical(("mode", box.Mode), ("allowed", "intersects, inside")));
            }
        }

        return new ValidatedBoundingBox(
            box.Min[0],
            box.Min[1],
            box.Min[2],
            box.Max[0],
            box.Max[1],
            box.Max[2],
            mode);
    }

    private static void ValidatePoint(IReadOnlyList<double>? point, string fieldName)
    {
        if (point is null || point.Count != 3)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                $"'{fieldName}' must contain exactly 3 coordinates [x, y, z] in metres.",
                $"Pass a 3-element array [x, y, z] of finite numbers in metres for '{fieldName}'.");
        }

        for (int i = 0; i < 3; i++)
        {
            if (double.IsNaN(point[i]) || double.IsInfinity(point[i]))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    $"'{fieldName}' coordinates must be finite numbers.",
                    $"Pass finite numbers in metres for '{fieldName}'.");
            }
        }
    }

    private static IReadOnlyList<ValidatedParameterFilter> ValidateParameterFilters(IReadOnlyList<ParameterFilterSpec>? filters)
    {
        if (filters is null || filters.Count == 0)
        {
            return Array.Empty<ValidatedParameterFilter>();
        }

        var result = new List<ValidatedParameterFilter>(filters.Count);
        for (int i = 0; i < filters.Count; i++)
        {
            ParameterFilterSpec? spec = filters[i];
            if (spec is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'parameterFilters' cannot contain null entries.",
                    "Provide valid objects with 'parameter', 'op', and optional 'value'.");
            }

            if (string.IsNullOrWhiteSpace(spec.Parameter))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'parameterFilters[].parameter' is required and cannot be empty.",
                    "Pass a built-in parameter id (e.g. 'WALL_BASE_OFFSET'), shared parameter GUID, or display name.");
            }

            if (string.IsNullOrWhiteSpace(spec.Op))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'parameterFilters[].op' is required and cannot be empty.",
                    "Use one of: eq, ne, lt, le, gt, ge, contains, startsWith, hasValue, hasNoValue.");
            }

            NameEntry<QueryOperator> opEntry = NameResolutionErrors.UnwrapOrThrow(
                OperatorResolver.Resolve(spec.Op.Trim()),
                spec.Op,
                "parameter filter operator",
                discoveryHint: "Use one of: eq, ne, lt, le, gt, ge, contains, startsWith, hasValue, hasNoValue.");
            QueryOperator op = opEntry.Key;

            bool hasValue = spec.Value.HasValue && spec.Value.Value.ValueKind != JsonValueKind.Null && spec.Value.Value.ValueKind != JsonValueKind.Undefined;

            if (op is QueryOperator.HasValue or QueryOperator.HasNoValue)
            {
                if (hasValue)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        $"Operator '{opEntry.Id}' does not accept a 'value'.",
                        $"Omit 'value' (or set it to null) when using '{opEntry.Id}'.");
                }

                result.Add(new ValidatedParameterFilter(spec.Parameter.Trim(), op, QueryFilterValue.None));
                continue;
            }

            if (!hasValue)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    $"Operator '{opEntry.Id}' requires a non-null 'value'.",
                    $"Provide a typed 'value' for operator '{opEntry.Id}', or use 'hasValue'/'hasNoValue' to test presence.");
            }

            QueryFilterValue parsedValue = ParseFilterValue(spec.Value!.Value, op, opEntry.Id);
            result.Add(new ValidatedParameterFilter(spec.Parameter.Trim(), op, parsedValue));
        }

        return result;
    }

    private static QueryFilterValue ParseFilterValue(JsonElement element, QueryOperator op, string opName)
    {
        QueryFilterValue value;
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                value = QueryFilterValue.FromText(element.GetString() ?? string.Empty);
                break;

            case JsonValueKind.Number:
                if (element.TryGetInt64(out long whole))
                {
                    value = QueryFilterValue.FromWholeNumber(whole);
                }
                else
                {
                    double real = element.GetDouble();
                    if (double.IsNaN(real) || double.IsInfinity(real))
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "'parameterFilters[].value' must be a finite number.",
                            "Pass a finite numeric value in SI units.");
                    }

                    value = QueryFilterValue.FromRealNumber(real);
                }

                break;

            case JsonValueKind.True:
                value = QueryFilterValue.FromBoolean(true);
                break;

            case JsonValueKind.False:
                value = QueryFilterValue.FromBoolean(false);
                break;

            default:
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'parameterFilters[].value' must be a JSON string, number, or boolean.",
                    "Pass a scalar value matching the parameter's storage type (for elementId parameters, pass the 64-bit integer id).");
        }

        if (op is QueryOperator.Contains or QueryOperator.StartsWith && value.Kind != QueryFilterValueKind.Text)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                $"Operator '{opName}' requires a string 'value'.",
                $"Pass a JSON string value when using '{opName}'.");
        }

        if (op is QueryOperator.Lt or QueryOperator.Le or QueryOperator.Gt or QueryOperator.Ge && value.Kind == QueryFilterValueKind.Boolean)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                $"Ordering operator '{opName}' cannot be used with a boolean value.",
                "Use 'eq' or 'ne' for boolean (Yes/No) parameters, or pass a number/string for ordering comparisons.");
        }

        return value;
    }

    private static ValidatedFieldSelection ValidateFields(IReadOnlyList<string>? fields)
    {
        if (fields is null)
        {
            return new ValidatedFieldSelection(
                IncludeName: true,
                IncludeCategory: true,
                IncludeType: true,
                IncludeLevel: true,
                IncludeBoundingBox: false,
                IncludeLocation: false,
                IncludeUniqueId: false,
                ParameterQueries: Array.Empty<string>());
        }

        bool name = false;
        bool category = false;
        bool type = false;
        bool level = false;
        bool boundingBox = false;
        bool location = false;
        bool uniqueId = false;
        var parameterQueries = new List<string>();
        var seenParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < fields.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(fields[i]))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'fields' cannot contain empty entries.",
                    "Use built-in field names ('name', 'category', 'type', 'level', 'uniqueId', 'boundingBox', 'location') and/or parameter ids/names.");
            }

            string trimmed = fields[i].Trim();
            if (string.Equals(trimmed, QueryFields.Name, StringComparison.OrdinalIgnoreCase))
            {
                name = true;
            }
            else if (string.Equals(trimmed, QueryFields.Category, StringComparison.OrdinalIgnoreCase))
            {
                category = true;
            }
            else if (string.Equals(trimmed, QueryFields.Type, StringComparison.OrdinalIgnoreCase))
            {
                type = true;
            }
            else if (string.Equals(trimmed, QueryFields.Level, StringComparison.OrdinalIgnoreCase))
            {
                level = true;
            }
            else if (string.Equals(trimmed, QueryFields.BoundingBox, StringComparison.OrdinalIgnoreCase))
            {
                boundingBox = true;
            }
            else if (string.Equals(trimmed, QueryFields.Location, StringComparison.OrdinalIgnoreCase))
            {
                location = true;
            }
            else if (string.Equals(trimmed, QueryFields.UniqueId, StringComparison.OrdinalIgnoreCase))
            {
                uniqueId = true;
            }
            else if (seenParameters.Add(trimmed))
            {
                parameterQueries.Add(trimmed);
            }
        }

        return new ValidatedFieldSelection(name, category, type, level, boundingBox, location, uniqueId, parameterQueries);
    }
}
