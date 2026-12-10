// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Content;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using ContractModelText = BIMproxy.Contracts.Model.ModelText;
using ContractParameterValue = BIMproxy.Contracts.Model.ParameterValue;

namespace BIMproxy.Revit.Parameters;

/// <summary>
/// Reads a Revit <see cref="Parameter"/> into a contract <see cref="ContractParameterValue"/> with explicit units and
/// privacy classification (string values are <see cref="DataClass.FreeText"/>; names and formatted display values are <see cref="DataClass.Technical"/>).
/// </summary>
public sealed class ParameterReader
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="text">Model text factory.</param>
    public ParameterReader(ModelTextFactory text)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <summary>Reads one parameter into its contract representation.</summary>
    /// <param name="doc">Owning document.</param>
    /// <param name="parameter">Revit parameter.</param>
    /// <param name="isInstance">True for an instance parameter; false for a type parameter.</param>
    /// <returns>The contract parameter value.</returns>
    public ContractParameterValue Read(Document doc, Parameter parameter, bool isInstance)
    {
        if (doc is null)
        {
            throw new ArgumentNullException(nameof(doc));
        }

        if (parameter is null)
        {
            throw new ArgumentNullException(nameof(parameter));
        }

        ParameterRef reference = ParameterCatalog.ToRef(parameter, _text);
        string storageType = MapStorageType(parameter.StorageType);
        ParameterData? value = null;
        string? unit = null;
        ContractModelText? displayValue = null;

        if (parameter.HasValue)
        {
            switch (parameter.StorageType)
            {
                case StorageType.String:
                    string? rawString = parameter.AsString();
                    if (rawString is not null)
                    {
                        value = ParameterData.FromText(_text.Create(rawString, DataClass.FreeText));
                    }

                    // No displayValue for string parameters: it would repeat the value (and displayValue has the data class of the value anyway).
                    break;

                case StorageType.Integer:
                    value = ParameterData.FromInteger(parameter.AsInteger());
                    displayValue = ReadDisplayValue(parameter, DataClass.Technical);
                    break;

                case StorageType.Double:
                    (double? converted, string? unitTypeId) = ParameterUnitConverter.ConvertDouble(doc, parameter);
                    if (converted is { } numeric)
                    {
                        value = ParameterData.FromDouble(numeric);
                    }

                    unit = unitTypeId;
                    displayValue = ReadDisplayValue(parameter, DataClass.Technical);
                    break;

                case StorageType.ElementId:
                    ElementId elementId = parameter.AsElementId();
                    DataClass referencedNameClass = DataClass.Technical;
                    if (elementId is not null && elementId != ElementId.InvalidElementId)
                    {
                        Element? target = doc.GetElement(elementId);
                        ElementRef elementRef = target is not null
                            ? RevitElements.ToRef(target)
                            : new ElementRef(RevitElements.ToInt64(elementId), string.Empty);
                        value = ParameterData.FromElement(elementRef);

                        // The display text is the name of the referenced element: same rule as get_element (ADR 0016).
                        // A room, area or space name is user free text; a level, type, phase or workset name is technical.
                        if (target?.Category is { } targetCategory && targetCategory.BuiltInCategory != BuiltInCategory.INVALID)
                        {
                            referencedNameClass = ElementNameClass.For(targetCategory.BuiltInCategory.ToString());
                        }
                    }

                    displayValue = ReadDisplayValue(parameter, referencedNameClass);
                    break;

                case StorageType.None:
                default:
                    break;
            }
        }

        return new ContractParameterValue(
            reference,
            storageType,
            value,
            unit,
            displayValue,
            parameter.IsReadOnly,
            parameter.IsShared,
            isInstance);
    }

    private ContractModelText? ReadDisplayValue(Parameter parameter, DataClass dataClass)
    {
        string? formatted = parameter.AsValueString();
        return string.IsNullOrEmpty(formatted) ? null : _text.Create(formatted, dataClass);
    }

    private static string MapStorageType(StorageType storageType) => storageType switch
    {
        StorageType.String => ParameterStorageTypes.Text,
        StorageType.Integer => ParameterStorageTypes.WholeNumber,
        StorageType.Double => ParameterStorageTypes.RealNumber,
        StorageType.ElementId => ParameterStorageTypes.ElementId,
        _ => ParameterStorageTypes.None,
    };
}
