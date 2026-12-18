// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Families;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Architecture;
using BIMproxy.Revit.Commands.Parameters;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>Shared helpers of <c>edit_family</c>: family parameters and types by name, values, profiles, undo.</summary>
internal static class FamilyEditSupport
{
    /// <summary>Short name of the Dimensions group of the Properties palette.</summary>
    public const string DimensionsGroup = "dimensions";

    /// <summary>Finds a family parameter by name (case-insensitive), or throws with the names in the details.</summary>
    public static FamilyParameter FindParameter(FamilyManager manager, string? name)
    {
        string wanted = (name ?? string.Empty).Trim();
        if (wanted.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' of the family parameter is required.", "Call edit_family 'list' to see the parameters.");
        }

        return TryFindParameter(manager, wanted)
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The family has no parameter of this name.",
                "Call edit_family 'list' to see the parameters.",
                ErrorDetails.Technical(("parameters", string.Join(", ", ParameterNames(manager).Take(50)))));
    }

    /// <summary>Finds a family parameter by name (case-insensitive), or null.</summary>
    public static FamilyParameter? TryFindParameter(FamilyManager manager, string name)
    {
        FamilyParameter? found = null;
        foreach (FamilyParameter parameter in manager.Parameters)
        {
            string current = parameter.Definition?.Name ?? string.Empty;
            if (string.Equals(current, name, StringComparison.Ordinal))
            {
                return parameter;
            }

            if (found is null && string.Equals(current, name, StringComparison.OrdinalIgnoreCase))
            {
                found = parameter;
            }
        }

        return found;
    }

    /// <summary>Finds a family type by name (case-insensitive), or throws with the names in the details.</summary>
    public static FamilyType FindType(FamilyManager manager, string? name)
    {
        string wanted = (name ?? string.Empty).Trim();
        if (wanted.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeName' is required.", "Call edit_family 'list' to see the types.");
        }

        return TryFindType(manager, wanted)
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The family has no type of this name.",
                "Call edit_family 'list' to see the types.",
                ErrorDetails.Technical(("types", string.Join(", ", TypeNames(manager).Take(50)))));
    }

    /// <summary>Finds a family type by name (case-insensitive), or null.</summary>
    public static FamilyType? TryFindType(FamilyManager manager, string name)
    {
        foreach (FamilyType type in manager.Types)
        {
            if (string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return type;
            }
        }

        return null;
    }

    /// <summary>Gets the names of the family parameters.</summary>
    public static List<string> ParameterNames(FamilyManager manager)
    {
        var names = new List<string>();
        foreach (FamilyParameter parameter in manager.Parameters)
        {
            names.Add(parameter.Definition?.Name ?? string.Empty);
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>Gets the names of the family types, sorted.</summary>
    public static List<string> TypeNames(FamilyManager manager)
    {
        var names = new List<string>();
        foreach (FamilyType type in manager.Types)
        {
            if (!string.IsNullOrWhiteSpace(type.Name))
            {
                names.Add(type.Name);
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>Gets the group id of a short group name.</summary>
    public static ForgeTypeId GroupId(string name) =>
        name == DimensionsGroup ? GroupTypeId.Geometry : ParameterDefinitionSupport.GroupId(name);

    /// <summary>Gets the short name of a group id.</summary>
    public static string GroupName(ForgeTypeId? id) =>
        id is not null && id == GroupTypeId.Geometry ? DimensionsGroup : ParameterDefinitionSupport.GroupName(id);

    /// <summary>Gets the short data type name of a family parameter.</summary>
    public static string DataTypeName(FamilyParameter parameter) =>
        ParameterDefinitionSupport.DataTypeName(parameter.Definition?.GetDataType());

    /// <summary>Gets the display value of a parameter in a type (m, m2, m3, degrees), or null when it has none.</summary>
    public static string? DisplayValue(FamilyType type, FamilyParameter parameter)
    {
        if (!type.HasValue(parameter))
        {
            return null;
        }

        string kind = DataTypeName(parameter);
        switch (parameter.StorageType)
        {
            case StorageType.String:
                return type.AsString(parameter);
            case StorageType.Integer:
                int? whole = type.AsInteger(parameter);
                return whole is null ? null : kind == "yes_no" ? (whole.Value != 0 ? "true" : "false") : whole.Value.ToString(CultureInfo.InvariantCulture);
            case StorageType.ElementId:
                ElementId? id = type.AsElementId(parameter);
                return id is null ? null : RevitElements.ToInt64(id).ToString(CultureInfo.InvariantCulture);
            case StorageType.Double:
                double? real = type.AsDouble(parameter);
                if (real is null)
                {
                    return null;
                }

                double shown = kind switch
                {
                    "length" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.Meters),
                    "area" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.SquareMeters),
                    "volume" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.CubicMeters),
                    "angle" => UnitUtils.ConvertFromInternalUnits(real.Value, UnitTypeId.Degrees),
                    _ => real.Value,
                };
                return shown.ToString("0.######", CultureInfo.InvariantCulture);
            default:
                return type.AsValueString(parameter);
        }
    }

    /// <summary>Gets whether the values of a parameter are free text (texts and URLs).</summary>
    public static bool IsText(FamilyParameter parameter) => parameter.StorageType == StorageType.String;

    /// <summary>Captures the value of a parameter in a type, as an undo step.</summary>
    public static FamilyUndoStep CaptureValue(FamilyType type, FamilyParameter parameter, string parameterName)
    {
        if (!type.HasValue(parameter))
        {
            return new FamilyUndoStep(FamilyUndoActions.Value, parameterName, type.Name, ValueKind: FamilyValueKinds.None);
        }

        return parameter.StorageType switch
        {
            StorageType.Double => new FamilyUndoStep(FamilyUndoActions.Value, parameterName, type.Name, ValueKind: FamilyValueKinds.Real, Value: FamilyUndoStep.Format(type.AsDouble(parameter) ?? 0)),
            StorageType.Integer => new FamilyUndoStep(FamilyUndoActions.Value, parameterName, type.Name, ValueKind: FamilyValueKinds.Whole, Value: FamilyUndoStep.Format(type.AsInteger(parameter) ?? 0)),
            StorageType.ElementId => new FamilyUndoStep(FamilyUndoActions.Value, parameterName, type.Name, ValueKind: FamilyValueKinds.ElementId, Value: FamilyUndoStep.Format(type.AsElementId(parameter) is { } id ? RevitElements.ToInt64(id) : -1)),
            _ => new FamilyUndoStep(FamilyUndoActions.Value, parameterName, type.Name, ValueKind: FamilyValueKinds.Text, Value: type.AsString(parameter) ?? string.Empty),
        };
    }

    /// <summary>Sets the value of a parameter in the current type from a JSON value in contract units.</summary>
    public static void SetValue(FamilyManager manager, FamilyParameter parameter, JsonElement value)
    {
        string kind = DataTypeName(parameter);
        switch (parameter.StorageType)
        {
            case StorageType.String when value.ValueKind == JsonValueKind.String:
                manager.Set(parameter, value.GetString() ?? string.Empty);
                return;
            case StorageType.Integer when kind == "yes_no" && value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                manager.Set(parameter, value.ValueKind == JsonValueKind.True ? 1 : 0);
                return;
            case StorageType.Integer when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int whole):
                manager.Set(parameter, whole);
                return;
            case StorageType.ElementId when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long id):
                manager.Set(parameter, id < 0 ? ElementId.InvalidElementId : new ElementId(id));
                return;
            case StorageType.Double when value.ValueKind == JsonValueKind.Number:
                double number = value.GetDouble();
                manager.Set(parameter, kind switch
                {
                    "length" => RevitUnits.ToFeet(number),
                    "area" => UnitUtils.ConvertToInternalUnits(number, UnitTypeId.SquareMeters),
                    "volume" => UnitUtils.ConvertToInternalUnits(number, UnitTypeId.CubicMeters),
                    "angle" => UnitUtils.ConvertToInternalUnits(number, UnitTypeId.Degrees),
                    _ => number,
                });
                return;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'value' does not fit the data type of the family parameter.",
            "Pass a string for text, an integer for integer, true or false for yes_no, an element id for material, and a number (m, m2, m3, degrees) for the others.",
            ErrorDetails.Technical(("dataType", kind)));
    }

    /// <summary>Runs <paramref name="body"/> with <paramref name="type"/> as the current type, then puts the current type back.</summary>
    public static void InType(FamilyManager manager, FamilyType type, Action body)
    {
        FamilyType? previous = manager.CurrentType;
        bool switched = previous is null || !string.Equals(previous.Name, type.Name, StringComparison.Ordinal);
        if (switched)
        {
            manager.CurrentType = type;
        }

        try
        {
            body();
        }
        finally
        {
            if (switched && previous is not null)
            {
                manager.CurrentType = previous;
            }
        }
    }

    /// <summary>Builds a closed loop on a work plane from points <c>[u, v]</c> in metres with arcs, validated first.</summary>
    public static OutlineSupport.Loop Loop(
        IReadOnlyList<IReadOnlyList<double>>? points,
        IReadOnlyList<WallArcInput>? arcs,
        double minSegmentMetres,
        Func<double, double, XYZ> map,
        string parameterName)
    {
        IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateLoop(points, arcs, minSegmentMetres, parameterName);
        var curves = new List<Curve>(edges.Count);
        foreach (OutlineEdge edge in edges)
        {
            XYZ start = map(edge.Start.X, edge.Start.Y);
            XYZ end = map(edge.End.X, edge.End.Y);
            if (edge.Arc is { } arc)
            {
                (double mx, double my) = arc.MidPoint;
                curves.Add(Arc.Create(start, end, map(mx, my)));
            }
            else
            {
                curves.Add(Line.CreateBound(start, end));
            }
        }

        return new OutlineSupport.Loop(curves, OutlineValidator.ToPolygon(edges));
    }

    /// <summary>Builds the outer loop (counter-clockwise in u, v) and its holes (clockwise), checked to lie inside it.</summary>
    public static CurveArrArray Profile(
        IReadOnlyList<IReadOnlyList<double>>? outline,
        IReadOnlyList<WallArcInput>? arcs,
        IReadOnlyList<OutlineHoleInput>? holes,
        double minSegmentMetres,
        Func<double, double, XYZ> map)
    {
        OutlineSupport.Loop outer = Loop(outline, arcs, minSegmentMetres, map, "outline");
        var loops = new CurveArrArray();
        loops.Append(ToArray(OutlineSupport.Oriented(outer, counterclockwise: true)));
        if (holes is { Count: > 0 })
        {
            if (holes.Count > OutlineValidator.MaxHoles)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'holes' has more than 20 holes.", "Split the form.");
            }

            var polygons = new List<IReadOnlyList<Point2D>>(holes.Count);
            for (int i = 0; i < holes.Count; i++)
            {
                OutlineHoleInput hole = holes[i] ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "A hole of 'holes' is empty.", "Give each hole as {\"outline\": [[u, v], ...]}.");
                OutlineSupport.Loop loop = Loop(hole.Outline, hole.Arcs, minSegmentMetres, map, "holes[" + (i + 1).ToString(CultureInfo.InvariantCulture) + "].outline");
                polygons.Add(loop.Polygon);
                loops.Append(ToArray(OutlineSupport.Oriented(loop, counterclockwise: false)));
            }

            OutlineValidator.ValidateHoles(outer.Polygon, polygons, minSegmentMetres);
        }

        return loops;
    }

    /// <summary>Copies curves into a Revit curve array.</summary>
    public static CurveArray ToArray(IEnumerable<Curve> curves)
    {
        var array = new CurveArray();
        foreach (Curve curve in curves)
        {
            array.Append(curve);
        }

        return array;
    }

    /// <summary>Converts a family vector in metres (or a direction) to internal units.</summary>
    public static XYZ ToXyz(FamilyVector vector, bool isPoint) =>
        isPoint ? new XYZ(RevitUnits.ToFeet(vector.X), RevitUnits.ToFeet(vector.Y), RevitUnits.ToFeet(vector.Z)) : new XYZ(vector.X, vector.Y, vector.Z);

    /// <summary>Stores the value of a parameter in a type under a key.</summary>
    public static FamilyStoredValue Store(FamilyType type, FamilyParameter parameter, string key)
    {
        FamilyUndoStep captured = CaptureValue(type, parameter, key);
        return new FamilyStoredValue(key, captured.ValueKind ?? FamilyValueKinds.None, captured.Value);
    }

    /// <summary>Captures what a deleted type needs to be made again: its name and the values set in it.</summary>
    public static FamilyUndoStep CaptureType(FamilyManager manager, FamilyType type)
    {
        var values = new List<FamilyStoredValue>();
        foreach (FamilyParameter parameter in manager.Parameters)
        {
            if (!parameter.IsDeterminedByFormula && !parameter.IsReporting && !parameter.IsReadOnly && type.HasValue(parameter))
            {
                values.Add(Store(type, parameter, parameter.Definition.Name));
            }
        }

        return new FamilyUndoStep(FamilyUndoActions.RestoreType, Type: type.Name, Name: manager.CurrentType?.Name, Values: values);
    }

    /// <summary>
    /// Captures what a removed parameter needs to be made again: definition, scope, formula, value in each type, the element
    /// parameters associated with it and the dimensions it labels.
    /// </summary>
    public static FamilyUndoStep CaptureParameter(Document document, FamilyManager manager, FamilyParameter parameter)
    {
        string name = parameter.Definition.Name;
        var values = new List<FamilyStoredValue>();
        if (string.IsNullOrEmpty(parameter.Formula) && !parameter.IsReporting)
        {
            foreach (FamilyType type in manager.Types)
            {
                values.Add(Store(type, parameter, type.Name));
            }
        }

        var links = new List<FamilyStoredLink>();
        foreach (Parameter associated in parameter.AssociatedParameters)
        {
            Element owner = associated.Element;
            string? key = ElementParameterResolver.CollectAll(owner, null).FirstOrDefault(s => s.Parameter.Id.Equals(associated.Id))?.CanonicalId;
            links.Add(new FamilyStoredLink(owner.UniqueId, key ?? associated.Definition.Name));
        }

        using (var collector = new FilteredElementCollector(document))
        {
            foreach (Dimension dimension in collector.OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (LabelOf(dimension) is { } label && label.Id.Equals(parameter.Id))
                {
                    links.Add(new FamilyStoredLink(dimension.UniqueId, null));
                }
            }
        }

        return new FamilyUndoStep(
            FamilyUndoActions.RestoreParameter,
            name,
            Instance: parameter.IsInstance,
            Formula: string.IsNullOrEmpty(parameter.Formula) ? null : parameter.Formula,
            Spec: parameter.Definition.GetDataType().TypeId,
            Group: parameter.Definition.GetGroupTypeId().TypeId,
            Values: values,
            Links: links);
    }

    // Reading the label of a dimension that cannot carry one (an alignment, a locked dimension) throws: it has none.
    private static FamilyParameter? LabelOf(Dimension dimension)
    {
        try
        {
            return dimension.FamilyLabel;
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            return null;
        }
    }

    /// <summary>Applies a <see cref="UndoOperationKind.RestoreFamily"/> operation (inside the undo transaction).</summary>
    public static void Undo(Document document, Element element, UndoOperation op, ElementParameterResolver resolver, Action<string, string> warn)
    {
        FamilyUndoStep? step = FamilyUndoStep.Decode(op.StringValue);
        if (step is null || !document.IsFamilyDocument)
        {
            return;
        }

        FamilyManager manager = document.FamilyManager;
        FamilyParameter? parameter = step.Parameter is { } name ? TryFindParameter(manager, name) : null;
        switch (step.Action)
        {
            case FamilyUndoActions.RemoveParameter when parameter is not null:
                manager.RemoveParameter(parameter);
                break;
            case FamilyUndoActions.RenameParameter when parameter is not null && step.Name is { } oldName:
                manager.RenameParameter(parameter, oldName);
                break;
            case FamilyUndoActions.Formula when parameter is not null:
                Partial(() => manager.SetFormula(parameter, string.IsNullOrEmpty(step.Name) ? null : step.Name), warn, "The formula of parameter '" + step.Parameter + "' could not be put back.");
                break;
            case FamilyUndoActions.Scope when parameter is not null && step.Instance is { } instance && parameter.IsInstance != instance:
                if (instance)
                {
                    manager.MakeInstance(parameter);
                }
                else
                {
                    manager.MakeType(parameter);
                }

                break;
            case FamilyUndoActions.Value when parameter is not null && step.Type is { } typeName && TryFindType(manager, typeName) is { } type:
                InType(manager, type, () => RestoreValue(manager, parameter, step.ValueKind, step.Value));
                break;
            case FamilyUndoActions.DeleteType when step.Type is { } added && TryFindType(manager, added) is { } addedType && manager.Types.Size > 1:
                manager.CurrentType = addedType;
                manager.DeleteCurrentType();
                if (step.Name is { } previous && TryFindType(manager, previous) is { } previousType)
                {
                    manager.CurrentType = previousType;
                }

                break;
            case FamilyUndoActions.RenameType when step.Type is { } renamed && step.Name is { } oldTypeName && TryFindType(manager, renamed) is { } renamedType:
                InType(manager, renamedType, () => manager.RenameCurrentType(oldTypeName));
                break;
            case FamilyUndoActions.Associate when step.Parameter is { } key:
                Parameter elementParameter = resolver.ResolveRequested(element, elementType: null, [key])[0].Parameter;
                FamilyParameter? previousFamily = step.Name is { Length: > 0 } familyName ? TryFindParameter(manager, familyName) : null;
                manager.AssociateElementParameterToFamilyParameter(elementParameter, previousFamily);
                break;
            case FamilyUndoActions.RestoreType when step.Type is { } deleted && TryFindType(manager, deleted) is null:
                RestoreType(manager, step, deleted, warn);
                break;
            case FamilyUndoActions.RestoreParameter when step.Parameter is { } removed && parameter is null:
                RestoreParameter(document, manager, step, removed, resolver, warn);
                break;
        }
    }

    private static void RestoreType(FamilyManager manager, FamilyUndoStep step, string typeName, Action<string, string> warn)
    {
        _ = manager.NewType(typeName);
        foreach (FamilyStoredValue value in step.Values ?? [])
        {
            if (TryFindParameter(manager, value.Key) is { IsDeterminedByFormula: false } parameter)
            {
                Partial(() => RestoreValue(manager, parameter, value.Kind, value.Value), warn, "The value of parameter '" + value.Key + "' in type '" + typeName + "' could not be put back.");
            }
        }

        if (step.Name is { } previous && TryFindType(manager, previous) is { } previousType)
        {
            manager.CurrentType = previousType;
        }
    }

    private static void RestoreParameter(Document document, FamilyManager manager, FamilyUndoStep step, string name, ElementParameterResolver resolver, Action<string, string> warn)
    {
        if (step.Spec is null || step.Group is null)
        {
            return;
        }

        FamilyParameter parameter = manager.AddParameter(name, new ForgeTypeId(step.Group), new ForgeTypeId(step.Spec), step.Instance == true);
        foreach (FamilyStoredValue value in step.Values ?? [])
        {
            if (TryFindType(manager, value.Key) is { } type)
            {
                Partial(() => InType(manager, type, () => RestoreValue(manager, parameter, value.Kind, value.Value)), warn, "The value of parameter '" + name + "' in type '" + value.Key + "' could not be put back.");
            }
        }

        if (step.Formula is { Length: > 0 } formula)
        {
            Partial(() => manager.SetFormula(parameter, formula), warn, "The formula of parameter '" + name + "' could not be put back.");
        }

        foreach (FamilyStoredLink link in step.Links ?? [])
        {
            Element? owner = document.GetElement(link.UniqueId);
            string what = link.Parameter is null ? "the label of dimension" : "the association of " + link.Parameter + " of element";
            string failure = "Not restored: " + what + " " + (owner is null ? link.UniqueId : RevitElements.ToInt64(owner.Id).ToString(CultureInfo.InvariantCulture)) + " with parameter '" + name + "'" + (owner is null ? " (the element no longer exists)." : ".");
            if (owner is null)
            {
                warn("undo_partial", failure);
                continue;
            }

            if (link.Parameter is null)
            {
                Partial(() => ((Dimension)owner).FamilyLabel = parameter, warn, failure);
            }
            else
            {
                Partial(() => manager.AssociateElementParameterToFamilyParameter(resolver.ResolveRequested(owner, elementType: null, [link.Parameter])[0].Parameter, parameter), warn, failure);
            }
        }
    }

    // A part of an undo Revit refuses is reported, never silently dropped, and the rest of the undo goes on.
    private static void Partial(Action body, Action<string, string> warn, string message)
    {
        try
        {
            body();
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            warn("undo_partial", message + " " + RevitMessage.Of(ex));
        }
        catch (Exception ex) when (ex is InvalidCastException or BimproxyException)
        {
            warn("undo_partial", message);
        }
    }

    private static void RestoreValue(FamilyManager manager, FamilyParameter parameter, string? kind, string? stored)
    {
        string value = stored ?? string.Empty;
        switch (kind)
        {
            case FamilyValueKinds.Real when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double real):
                manager.Set(parameter, real);
                break;
            case FamilyValueKinds.Whole when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int whole):
                manager.Set(parameter, whole);
                break;
            case FamilyValueKinds.ElementId when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id):
                manager.Set(parameter, id < 0 ? ElementId.InvalidElementId : new ElementId(id));
                break;
            case FamilyValueKinds.Text:
                manager.Set(parameter, value);
                break;
        }
    }
}
