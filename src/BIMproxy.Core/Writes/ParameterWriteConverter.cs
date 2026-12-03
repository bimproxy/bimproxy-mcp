// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Writes;

/// <summary>Physical quantity specification kind of a Revit numeric parameter for write conversion.</summary>
public enum ParameterSpecKind
{
    /// <summary>Non-double or unitless double parameter.</summary>
    None = 0,

    /// <summary>Length specification (default SI unit: metres).</summary>
    Length = 1,

    /// <summary>Area specification (default SI unit: square metres).</summary>
    Area = 2,

    /// <summary>Volume specification (default SI unit: cubic metres).</summary>
    Volume = 3,

    /// <summary>Angle specification (default SI unit: degrees for <c>set_parameters</c>).</summary>
    Angle = 4,

    /// <summary>Any other measurable specification (uses parameter/document ForgeTypeId unit).</summary>
    OtherMeasurable = 5,
}

/// <summary>Revit-independent metadata describing a resolved target parameter before value conversion.</summary>
/// <param name="ElementId">Requested 64-bit ElementId (for error details).</param>
/// <param name="ParameterKey">Technical canonical identifier (built-in id, shared GUID, or param id).</param>
/// <param name="StorageKind">Revit parameter storage type.</param>
/// <param name="IsReadOnly">Whether Revit marks the parameter read-only.</param>
/// <param name="IsBoolean">True when the parameter is an integer Yes/No parameter (<c>SpecTypeId.Boolean.YesNo</c>).</param>
/// <param name="SpecKind">Physical quantity kind for double parameters.</param>
/// <param name="ExpectedUnitId">Expected ForgeTypeId unit identifier (e.g. <c>autodesk.unit.unit:meters-1.0.1</c>), or null when unitless/non-double.</param>
/// <param name="ExpectedUnitLabel">Human-readable unit label for hints (e.g. <c>metres</c>, <c>degrees</c>), or null when unitless/non-double.</param>
public sealed record ParameterTargetDescriptor(
    long ElementId,
    string ParameterKey,
    ParameterStorageKind StorageKind,
    bool IsReadOnly,
    bool IsBoolean = false,
    ParameterSpecKind SpecKind = ParameterSpecKind.None,
    string? ExpectedUnitId = null,
    string? ExpectedUnitLabel = null);

/// <summary>Validated and converted parameter value ready to be assigned to a Revit <c>Parameter</c>.</summary>
public readonly struct ConvertedParameterValue : IEquatable<ConvertedParameterValue>
{
    private ConvertedParameterValue(
        ParameterStorageKind storageKind,
        string? stringValue,
        int intValue,
        double doubleValue,
        long elementIdValue)
    {
        StorageKind = storageKind;
        StringValue = stringValue;
        IntValue = intValue;
        DoubleValue = doubleValue;
        ElementIdValue = elementIdValue;
    }

    /// <summary>Gets the target Revit storage type.</summary>
    public ParameterStorageKind StorageKind { get; }

    /// <summary>Gets the string value when <see cref="StorageKind"/> is <see cref="ParameterStorageKind.Text"/>.</summary>
    public string? StringValue { get; }

    /// <summary>Gets the 32-bit integer value (or 0/1 for Yes/No) when <see cref="StorageKind"/> is <see cref="ParameterStorageKind.WholeNumber"/>.</summary>
    public int IntValue { get; }

    /// <summary>Gets the value in Revit internal units when <see cref="StorageKind"/> is <see cref="ParameterStorageKind.RealNumber"/>.</summary>
    public double DoubleValue { get; }

    /// <summary>Gets the 64-bit ElementId value (-1 for InvalidElementId) when <see cref="StorageKind"/> is <see cref="ParameterStorageKind.ElementId"/>.</summary>
    public long ElementIdValue { get; }

    /// <summary>Creates a string value.</summary>
    /// <param name="value">Text value.</param>
    /// <returns>The converted value.</returns>
    public static ConvertedParameterValue FromText(string value) =>
        new(ParameterStorageKind.Text, value ?? string.Empty, 0, 0, -1L);

    /// <summary>Creates an integer value.</summary>
    /// <param name="value">32-bit integer (or 0/1 for Yes/No).</param>
    /// <returns>The converted value.</returns>
    public static ConvertedParameterValue FromWholeNumber(int value) =>
        new(ParameterStorageKind.WholeNumber, null, value, 0, -1L);

    /// <summary>Creates a double value in Revit internal units.</summary>
    /// <param name="internalValue">Finite value in Revit internal units.</param>
    /// <returns>The converted value.</returns>
    public static ConvertedParameterValue FromRealNumber(double internalValue) =>
        new(ParameterStorageKind.RealNumber, null, 0, internalValue, -1L);

    /// <summary>Creates an ElementId value (-1 for InvalidElementId).</summary>
    /// <param name="elementId">64-bit ElementId or -1.</param>
    /// <returns>The converted value.</returns>
    public static ConvertedParameterValue FromElementId(long elementId) =>
        new(ParameterStorageKind.ElementId, null, 0, 0, elementId);

    /// <inheritdoc />
    public bool Equals(ConvertedParameterValue other) => StorageKind == other.StorageKind && StorageKind switch
    {
        ParameterStorageKind.Text => string.Equals(StringValue, other.StringValue, StringComparison.Ordinal),
        ParameterStorageKind.WholeNumber => IntValue == other.IntValue,
        ParameterStorageKind.RealNumber => DoubleValue.Equals(other.DoubleValue),
        ParameterStorageKind.ElementId => ElementIdValue == other.ElementIdValue,
        _ => true,
    };

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ConvertedParameterValue other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StorageKind switch
    {
        ParameterStorageKind.Text => StringComparer.Ordinal.GetHashCode(StringValue ?? string.Empty),
        ParameterStorageKind.WholeNumber => IntValue.GetHashCode(),
        ParameterStorageKind.RealNumber => DoubleValue.GetHashCode(),
        ParameterStorageKind.ElementId => ElementIdValue.GetHashCode(),
        _ => 0,
    };

    /// <summary>Equality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when equal.</returns>
    public static bool operator ==(ConvertedParameterValue left, ConvertedParameterValue right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when different.</returns>
    public static bool operator !=(ConvertedParameterValue left, ConvertedParameterValue right) => !left.Equals(right);
}

/// <summary>
/// Pure validation and typed value conversion for <c>set_parameters</c>.
/// Enforces storage-type matching, read-only refusal, SI unit conversion, and actionable error hints naming
/// expected types and units before touching Revit.
/// </summary>
public static class ParameterWriteConverter
{
    /// <summary>Exact international foot length in metres (Revit internal length unit).</summary>
    public const double MetresPerFoot = 0.3048;

    /// <summary>Default ForgeTypeId unit for length parameters.</summary>
    public const string DefaultLengthUnitId = "autodesk.unit.unit:meters-1.0.1";

    /// <summary>Default ForgeTypeId unit for area parameters.</summary>
    public const string DefaultAreaUnitId = "autodesk.unit.unit:squareMeters-1.0.1";

    /// <summary>Default ForgeTypeId unit for volume parameters.</summary>
    public const string DefaultVolumeUnitId = "autodesk.unit.unit:cubicMeters-1.0.1";

    /// <summary>Default ForgeTypeId unit for angle parameters in <c>set_parameters</c>.</summary>
    public const string DefaultAngleUnitId = "autodesk.unit.unit:degrees-1.0.1";

    /// <summary>Validates the syntactic shape of <see cref="SetParametersRequest.Changes"/> (1 to 500 entries).</summary>
    /// <param name="changes">Requested parameter changes.</param>
    /// <param name="maxChanges">Maximum accepted entries (default <see cref="SetParametersTool.MaxChanges"/>).</param>
    public static void ValidateRequestEntries(IReadOnlyList<ParameterChangeInput>? changes, int maxChanges = SetParametersTool.MaxChanges)
    {
        if (changes is null || changes.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'changes' must contain at least 1 parameter assignment.",
                "Pass 1 to 500 entries of { id, parameter, value } in 'changes'.");
        }

        if (changes.Count > maxChanges)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'changes' accepts at most {0} entries per call.", maxChanges),
                string.Format(CultureInfo.InvariantCulture, "Split the update into calls of at most {0} parameter changes.", maxChanges),
                ErrorDetails.Technical(("count", changes.Count.ToString(CultureInfo.InvariantCulture)), ("max", maxChanges.ToString(CultureInfo.InvariantCulture))));
        }

        for (int i = 0; i < changes.Count; i++)
        {
            ParameterChangeInput? entry = changes[i];
            if (entry is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'changes' cannot contain null entries.",
                    "Provide valid objects with 'id', 'parameter', and 'value'.",
                    ErrorDetails.Technical(("index", i.ToString(CultureInfo.InvariantCulture))));
            }

            if (entry.Id <= 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Every 'changes[].id' must be a positive 64-bit ElementId.",
                    "Pass valid ElementId values returned by read tools.",
                    ErrorDetails.Technical(
                        ("index", i.ToString(CultureInfo.InvariantCulture)),
                        ("id", entry.Id.ToString(CultureInfo.InvariantCulture))));
            }

            if (string.IsNullOrWhiteSpace(entry.Parameter))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Every 'changes[].parameter' must be a non-empty parameter id, GUID, or display name.",
                    "Pass a built-in parameter id (e.g. 'ALL_MODEL_INSTANCE_COMMENTS'), shared GUID, or display name.",
                    ErrorDetails.Technical(
                        ("index", i.ToString(CultureInfo.InvariantCulture)),
                        ("elementId", entry.Id.ToString(CultureInfo.InvariantCulture))));
            }

            if (entry.Value.ValueKind == JsonValueKind.Undefined)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Every 'changes[]' entry must include a 'value'.",
                    "Pass a typed JSON value matching the parameter's storage type.",
                    ErrorDetails.Technical(
                        ("index", i.ToString(CultureInfo.InvariantCulture)),
                        ("elementId", entry.Id.ToString(CultureInfo.InvariantCulture))));
            }

            if (entry.Unit is not null && string.IsNullOrWhiteSpace(entry.Unit))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'changes[].unit' cannot be empty or whitespace when provided.",
                    "Pass a valid Revit ForgeTypeId unit (e.g. 'autodesk.unit.unit:meters-1.0.1') or omit 'unit'.",
                    ErrorDetails.Technical(
                        ("index", i.ToString(CultureInfo.InvariantCulture)),
                        ("elementId", entry.Id.ToString(CultureInfo.InvariantCulture))));
            }
        }
    }

    /// <summary>
    /// Validates <paramref name="value"/> against <paramref name="target"/> and converts it into a typed
    /// Revit-internal <see cref="ConvertedParameterValue"/>.
    /// </summary>
    /// <param name="target">Resolved target parameter metadata.</param>
    /// <param name="value">JSON value supplied by the caller.</param>
    /// <param name="explicitUnit">Optional explicit ForgeTypeId unit string.</param>
    /// <param name="convertDoubleToInternal">
    /// Optional Revit <c>UnitUtils.ConvertToInternalUnits</c> adapter; when null, uses exact pure SI-to-Revit-internal factors.
    /// </param>
    /// <returns>The validated, converted parameter value.</returns>
    public static ConvertedParameterValue Convert(
        ParameterTargetDescriptor target,
        JsonElement value,
        string? explicitUnit = null,
        Func<double, double>? convertDoubleToInternal = null)
    {
        if (target is null)
        {
            throw new ArgumentNullException(nameof(target));
        }

        string elementIdText = target.ElementId.ToString(CultureInfo.InvariantCulture);

        if (target.IsReadOnly)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Parameter '{0}' on element {1} is read-only and cannot be modified.", target.ParameterKey, elementIdText),
                "Inspect 'isReadOnly' with get_parameters; computed or constrained parameters cannot be written directly.",
                ErrorDetails.Technical(
                    ("elementId", elementIdText),
                    ("parameter", target.ParameterKey),
                    ("isReadOnly", "true")));
        }

        if (explicitUnit is not null && (target.StorageKind != ParameterStorageKind.RealNumber || target.SpecKind == ParameterSpecKind.None))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'unit' cannot be specified for parameter '{0}' because it is not a measurable double parameter.", target.ParameterKey),
                "Omit 'unit' for string, integer, boolean, elementId, or unitless double parameters.",
                ErrorDetails.Technical(
                    ("elementId", elementIdText),
                    ("parameter", target.ParameterKey),
                    ("unit", explicitUnit)));
        }

        return target.StorageKind switch
        {
            ParameterStorageKind.Text => ConvertText(target, value, elementIdText),
            ParameterStorageKind.WholeNumber => target.IsBoolean
                ? ConvertBoolean(target, value, elementIdText)
                : ConvertInteger(target, value, elementIdText),
            ParameterStorageKind.RealNumber => ConvertDouble(target, value, elementIdText, convertDoubleToInternal),
            ParameterStorageKind.ElementId => ConvertElementId(target, value, elementIdText),
            _ => throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Parameter '{0}' has storage type 'none' and cannot be modified.", target.ParameterKey),
                "Choose a writable parameter with storage type string, integer, double, or elementId.",
                ErrorDetails.Technical(
                    ("elementId", elementIdText),
                    ("parameter", target.ParameterKey),
                    ("expectedType", "none"))),
        };
    }

    /// <summary>
    /// Converts a canonical SI numeric value (metres, m², m³, degrees) to Revit internal units
    /// (feet, ft², ft³, radians). Used as the pure reference conversion in unit tests.
    /// </summary>
    /// <param name="siValue">Numeric value in canonical SI units.</param>
    /// <param name="specKind">Physical specification kind.</param>
    /// <returns>Value in Revit internal units.</returns>
    public static double ConvertSiToRevitInternal(double siValue, ParameterSpecKind specKind) => specKind switch
    {
        ParameterSpecKind.Length => siValue / MetresPerFoot,
        ParameterSpecKind.Area => siValue / (MetresPerFoot * MetresPerFoot),
        ParameterSpecKind.Volume => siValue / (MetresPerFoot * MetresPerFoot * MetresPerFoot),
        ParameterSpecKind.Angle => siValue * (Math.PI / 180.0),
        _ => siValue,
    };

    /// <summary>Builds the one-line technical summary for <c>set_parameters</c> (never contains model text).</summary>
    /// <param name="changeCount">Number of parameter assignments requested.</param>
    /// <param name="directElementCount">Number of distinct directly targeted instance elements.</param>
    /// <param name="modifiedTypeCount">Number of distinct targeted element types.</param>
    /// <param name="affectedTypeInstanceCount">Number of distinct instances belonging to modified types.</param>
    /// <returns>Technical summary string.</returns>
    public static string BuildPlanSummary(
        int changeCount,
        int directElementCount,
        int modifiedTypeCount,
        int affectedTypeInstanceCount)
    {
        if (modifiedTypeCount == 0)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Set {0} parameter(s) on {1} element(s).",
                changeCount,
                directElementCount);
        }

        if (directElementCount == 0)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "Set {0} type parameter(s) on {1} type(s) (affecting {2} instance(s)).",
                changeCount,
                modifiedTypeCount,
                affectedTypeInstanceCount);
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "Set {0} parameter(s) on {1} element(s) and {2} type(s) (affecting {3} type instance(s)).",
            changeCount,
            directElementCount,
            modifiedTypeCount,
            affectedTypeInstanceCount);
    }

    private static ConvertedParameterValue ConvertText(ParameterTargetDescriptor target, JsonElement value, string elementIdText)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return ConvertedParameterValue.FromText(value.GetString() ?? string.Empty);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Wrong value type for string parameter '{0}'.", target.ParameterKey),
            string.Format(CultureInfo.InvariantCulture, "Pass a JSON string for parameter '{0}' (expected type: string; pass \"\" to clear).", target.ParameterKey),
            ErrorDetails.Technical(
                ("elementId", elementIdText),
                ("parameter", target.ParameterKey),
                ("expectedType", "string"),
                ("actualType", DescribeJsonKind(value))));
    }

    private static ConvertedParameterValue ConvertBoolean(ParameterTargetDescriptor target, JsonElement value, string elementIdText)
    {
        if (value.ValueKind == JsonValueKind.True)
        {
            return ConvertedParameterValue.FromWholeNumber(1);
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return ConvertedParameterValue.FromWholeNumber(0);
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int numeric) && (numeric == 0 || numeric == 1))
        {
            return ConvertedParameterValue.FromWholeNumber(numeric);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Wrong value type for Yes/No parameter '{0}'.", target.ParameterKey),
            string.Format(CultureInfo.InvariantCulture, "Pass a JSON boolean (true or false) for Yes/No parameter '{0}' (expected type: boolean).", target.ParameterKey),
            ErrorDetails.Technical(
                ("elementId", elementIdText),
                ("parameter", target.ParameterKey),
                ("expectedType", "boolean"),
                ("actualType", DescribeJsonKind(value))));
    }

    private static ConvertedParameterValue ConvertInteger(ParameterTargetDescriptor target, JsonElement value, string elementIdText)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int intValue))
        {
            return ConvertedParameterValue.FromWholeNumber(intValue);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Wrong value type for integer parameter '{0}'.", target.ParameterKey),
            string.Format(CultureInfo.InvariantCulture, "Pass a 32-bit JSON integer for parameter '{0}' (expected type: integer).", target.ParameterKey),
            ErrorDetails.Technical(
                ("elementId", elementIdText),
                ("parameter", target.ParameterKey),
                ("expectedType", "integer"),
                ("actualType", DescribeJsonKind(value))));
    }

    private static ConvertedParameterValue ConvertDouble(
        ParameterTargetDescriptor target,
        JsonElement value,
        string elementIdText,
        Func<double, double>? convertDoubleToInternal)
    {
        string expectedUnit = FormatExpectedUnit(target);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double raw) || double.IsNaN(raw) || double.IsInfinity(raw))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Wrong value type for numeric parameter '{0}'.", target.ParameterKey),
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Pass a finite JSON number in {0} for parameter '{1}' (expected type: number).",
                    expectedUnit,
                    target.ParameterKey),
                ErrorDetails.Technical(
                    ("elementId", elementIdText),
                    ("parameter", target.ParameterKey),
                    ("expectedType", "double"),
                    ("expectedUnit", target.ExpectedUnitId ?? "unitless"),
                    ("actualType", DescribeJsonKind(value))));
        }

        double internalValue = convertDoubleToInternal is not null
            ? convertDoubleToInternal(raw)
            : ConvertSiToRevitInternal(raw, target.SpecKind);

        if (double.IsNaN(internalValue) || double.IsInfinity(internalValue))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Numeric value for parameter '{0}' is out of range after unit conversion.", target.ParameterKey),
                string.Format(CultureInfo.InvariantCulture, "Pass a finite number in {0} within Revit's supported range.", expectedUnit),
                ErrorDetails.Technical(
                    ("elementId", elementIdText),
                    ("parameter", target.ParameterKey),
                    ("expectedUnit", target.ExpectedUnitId ?? "unitless")));
        }

        return ConvertedParameterValue.FromRealNumber(internalValue);
    }

    private static ConvertedParameterValue ConvertElementId(ParameterTargetDescriptor target, JsonElement value, string elementIdText)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return ConvertedParameterValue.FromElementId(-1L);
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long numericId))
        {
            if (numericId > 0 || numericId == -1L)
            {
                return ConvertedParameterValue.FromElementId(numericId);
            }
        }
        else if (value.ValueKind == JsonValueKind.Object && TryReadElementRefId(value, out long refId))
        {
            if (refId > 0 || refId == -1L)
            {
                return ConvertedParameterValue.FromElementId(refId);
            }
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Wrong value type for elementId parameter '{0}'.", target.ParameterKey),
            string.Format(
                CultureInfo.InvariantCulture,
                "Pass a positive 64-bit integer ElementId (or -1 / null to clear, or an {{ id }} object) for parameter '{0}' (expected type: elementId).",
                target.ParameterKey),
            ErrorDetails.Technical(
                ("elementId", elementIdText),
                ("parameter", target.ParameterKey),
                ("expectedType", "elementId"),
                ("actualType", DescribeJsonKind(value))));
    }

    private static bool TryReadElementRefId(JsonElement obj, out long id)
    {
        id = 0;
        bool hasId = false;
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, "id", StringComparison.Ordinal))
            {
                if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt64(out id))
                {
                    return false;
                }

                hasId = true;
            }
            else if (string.Equals(prop.Name, "uniqueId", StringComparison.Ordinal))
            {
                if (prop.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return hasId;
    }

    private static string FormatExpectedUnit(ParameterTargetDescriptor target)
    {
        if (string.IsNullOrEmpty(target.ExpectedUnitId))
        {
            return "unitless units";
        }

        if (string.IsNullOrEmpty(target.ExpectedUnitLabel)
            || string.Equals(target.ExpectedUnitLabel, target.ExpectedUnitId, StringComparison.Ordinal))
        {
            return target.ExpectedUnitId!;
        }

        return target.ExpectedUnitLabel + " (" + target.ExpectedUnitId + ")";
    }

    private static string DescribeJsonKind(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => element.TryGetInt64(out _) ? "integer" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        _ => "undefined",
    };
}
