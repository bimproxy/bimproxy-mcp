// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>The energy settings of the project as named values: read and written as text, in the units of the contract.</summary>
internal static class EnergySettingsSupport
{
    private const double FeetPerMetre = 1 / 0.3048;

    private static readonly List<EnergySetting> Settings =
    [
        Choice("analysisType", static s => s.AnalysisType, static (s, v) => s.AnalysisType = v),
        Choice("buildingType", static s => s.BuildingType, static (s, v) => s.BuildingType = v),
        Choice("exportComplexity", static s => s.ExportComplexity, static (s, v) => s.ExportComplexity = v),
        Choice("buildingEnvelopeMethod", static s => s.BuildingEnvelopeDeterminationMethod, static (s, v) => s.BuildingEnvelopeDeterminationMethod = v),
        ExportCategory(),
        Bool("includeThermalProperties", static s => s.IncludeThermalProperties, static (s, v) => s.IncludeThermalProperties = v),
        Bool("useCurrentViewOnly", static s => s.UseCurrentViewOnly, static (s, v) => s.UseCurrentViewOnly = v),
        Length("sliverSpaceTolerance", static s => s.SliverSpaceTolerance, static (s, v) => s.SliverSpaceTolerance = v),
        Length("analyticalGridCellSize", static s => s.AnalyticalGridCellSize, static (s, v) => s.AnalyticalGridCellSize = v),
        Level("groundPlane", static s => s.GroundPlane, static (s, v) => s.GroundPlane = v),
        Phase("projectPhase", static s => s.ProjectPhase, static (s, v) => s.ProjectPhase = v),
        Bool("dividePerimeter", static s => s.DividePerimeter, static (s, v) => s.DividePerimeter = v),
        Length("coreOffset", static s => s.CoreOffset, static (s, v) => s.CoreOffset = v),
        Fraction("percentageGlazing", static s => s.PercentageGlazing, static (s, v) => s.PercentageGlazing = v),
        Fraction("percentageSkylights", static s => s.PercentageSkylights, static (s, v) => s.PercentageSkylights = v),
        Choice("serviceType", static s => s.ServiceType, static (s, v) => s.ServiceType = v),
        Choice("projectReportType", static s => s.ProjectReportType, static (s, v) => s.ProjectReportType = v),
        Choice("buildingConstructionClass", static s => s.BuildingConstructionClass, static (s, v) => s.BuildingConstructionClass = v),
        Bool("useHeatingCredits", static s => s.UseHeatingCredits, static (s, v) => s.UseHeatingCredits = v),
        Bool("useAirChangesPerHour", static s => s.UseAirChangesPerHour, static (s, v) => s.UseAirChangesPerHour = v),
    ];

    /// <summary>Gets the setting names.</summary>
    public static IEnumerable<string> Names => Settings.Select(static s => s.Name);

    /// <summary>Gets the energy settings element of the document, or null when it has none (a family document).</summary>
    public static EnergyDataSettings? Of(Document document) => EnergySettingsCompatibility.Of(document);

    /// <summary>Finds a setting by name (case-insensitive).</summary>
    public static EnergySetting? Find(string? name) =>
        Settings.FirstOrDefault(s => string.Equals(s.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Gets every setting, in listing order.</summary>
    public static IReadOnlyList<EnergySetting> All => Settings;

    /// <summary>Applies one inverse operation of kind <see cref="UndoOperationKind.RestoreEnergySettings"/>.</summary>
    public static void Undo(Document document, UndoOperation op)
    {
        if (op.ParameterKey is null || op.StringValue is null || Find(op.ParameterKey) is not { } setting || Of(document) is not { } settings)
        {
            return;
        }

        setting.Write(document, settings, op.StringValue);
    }

    private static string Number(double value) => Math.Round(value, 6).ToString("R", CultureInfo.InvariantCulture);

    private static double ParseNumber(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string CamelCase(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);

    private static EnergySetting Bool(string name, Func<EnergyDataSettings, bool> get, Action<EnergyDataSettings, bool> set) =>
        new(
            name,
            "boolean",
            null,
            (_, s) => get(s) ? "true" : "false",
            (_, s, v) => set(s, v == "true"),
            _ => ["true", "false"]);

    private static EnergySetting Length(string name, Func<EnergyDataSettings, double> get, Action<EnergyDataSettings, double> set) =>
        Scaled(name, "m", FeetPerMetre, get, set);

    private static EnergySetting Fraction(string name, Func<EnergyDataSettings, double> get, Action<EnergyDataSettings, double> set) =>
        Scaled(name, "fraction", 1, get, set);

    // 'perUnit' converts the contract unit to Revit's internal one.
    private static EnergySetting Scaled(string name, string unit, double perUnit, Func<EnergyDataSettings, double> get, Action<EnergyDataSettings, double> set) =>
        new(
            name,
            "number",
            unit,
            (_, s) => Number(get(s) / perUnit),
            (_, s, v) => set(s, ParseNumber(v) * perUnit),
            null);

    private static EnergySetting Choice<T>(string name, Func<EnergyDataSettings, T> get, Action<EnergyDataSettings, T> set)
        where T : struct, Enum =>
        new(
            name,
            "choice",
            null,
            (_, s) => CamelCase(get(s).ToString()),
            (_, s, v) => set(s, EnumValues.All<T>().First(e => string.Equals(CamelCase(e.ToString()), v, StringComparison.OrdinalIgnoreCase))),
            _ => EnumValues.All<T>().Select(e => CamelCase(e.ToString())).ToList());

    private static EnergySetting ExportCategory() =>
        new(
            "exportCategory",
            "choice",
            null,
            (_, s) => s.ExportCategory == new ElementId(BuiltInCategory.OST_MEPSpaces) ? "spaces" : "rooms",
            (_, s, v) => s.ExportCategory = new ElementId(v == "spaces" ? BuiltInCategory.OST_MEPSpaces : BuiltInCategory.OST_Rooms),
            _ => ["rooms", "spaces"]);

    private static EnergySetting Level(string name, Func<EnergyDataSettings, ElementId> get, Action<EnergyDataSettings, ElementId> set) =>
        new(
            name,
            "level",
            null,
            (_, s) => Id(get(s)),
            (_, s, v) => set(s, ToId(v)),
            document => ["-1", .. new FilteredElementCollector(document).OfClass(typeof(Autodesk.Revit.DB.Level)).Select(e => RevitElements.ToInt64(e.Id).ToString(CultureInfo.InvariantCulture))]);

    private static EnergySetting Phase(string name, Func<EnergyDataSettings, ElementId> get, Action<EnergyDataSettings, ElementId> set) =>
        new(
            name,
            "phase",
            null,
            (_, s) => Id(get(s)),
            (_, s, v) => set(s, ToId(v)),
            document => [.. document.Phases.Cast<Autodesk.Revit.DB.Phase>().Select(p => RevitElements.ToInt64(p.Id).ToString(CultureInfo.InvariantCulture))]);

    private static string Id(ElementId id) => id == ElementId.InvalidElementId ? "-1" : RevitElements.ToInt64(id).ToString(CultureInfo.InvariantCulture);

    private static ElementId ToId(string text)
    {
        long value = long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
        return value < 0 ? ElementId.InvalidElementId : new ElementId(value);
    }
}

/// <summary>One energy setting: how to read it as text, write it from text and list its valid choices.</summary>
internal sealed class EnergySetting
{
    private readonly Func<Document, EnergyDataSettings, string> _read;
    private readonly Action<Document, EnergyDataSettings, string> _write;
    private readonly Func<Document, IReadOnlyList<string>>? _choices;

    public EnergySetting(
        string name,
        string type,
        string? unit,
        Func<Document, EnergyDataSettings, string> read,
        Action<Document, EnergyDataSettings, string> write,
        Func<Document, IReadOnlyList<string>>? choices)
    {
        Name = name;
        Type = type;
        Unit = unit;
        _read = read;
        _write = write;
        _choices = choices;
    }

    public string Name { get; }

    public string Type { get; }

    public string? Unit { get; }

    public string Read(Document document, EnergyDataSettings settings) => _read(document, settings);

    public void Write(Document document, EnergyDataSettings settings, string value) => _write(document, settings, value);

    public IReadOnlyList<string>? Choices(Document document) => _choices?.Invoke(document);

    /// <summary>
    /// Converts a value of the request to the text form of this setting, or throws an invalid-arguments error that lists
    /// the valid choices.
    /// </summary>
    public string Canonical(Document document, System.Text.Json.JsonElement value)
    {
        switch (Type)
        {
            case "boolean":
                if (value.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                {
                    return value.GetBoolean() ? "true" : "false";
                }

                throw Wrong("true or false");
            case "number":
                if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetDouble(out double number) && !double.IsNaN(number) && !double.IsInfinity(number))
                {
                    return number.ToString("R", CultureInfo.InvariantCulture);
                }

                throw Wrong("a number" + (Unit is null ? string.Empty : " in " + Unit));
            case "choice":
                {
                    IReadOnlyList<string> choices = Choices(document) ?? [];
                    string? text = value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
                    string? match = choices.FirstOrDefault(c => string.Equals(c, text?.Trim(), StringComparison.OrdinalIgnoreCase));
                    return match ?? throw Wrong("one of: " + string.Join(", ", choices));
                }

            default:
                {
                    if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt64(out long id))
                    {
                        bool known = id < 0 ? Type == "level" : (Choices(document) ?? []).Contains(id.ToString(CultureInfo.InvariantCulture));
                        if (known)
                        {
                            return id < 0 ? "-1" : id.ToString(CultureInfo.InvariantCulture);
                        }
                    }

                    throw Wrong("the id of a " + Type + " of this document" + (Type == "level" ? ", or -1 to reset" : string.Empty));
                }
        }
    }

    private BimproxyException Wrong(string expected) =>
        new(ErrorCodes.InvalidArguments, "The value of '" + Name + "' must be " + expected + ".", "Pass a value of the type listed for the setting.");
}
