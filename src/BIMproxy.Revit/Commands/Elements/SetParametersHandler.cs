// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// <c>set_parameters</c> (core, Write): atomically updates 1 to 500 instance or type parameters with typed values,
/// explicit SI/ForgeTypeId unit conversion, pre-transaction validation, type-instance impact counting, and before/after
/// display values.
/// </summary>
public sealed class SetParametersHandler : RevitWriteHandler<SetParametersRequest, SetParametersResult>
{
    private const double InternalDoubleTolerance = 1e-9;

    private readonly ElementParameterResolver _resolver;
    private readonly ParameterReader _reader;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="resolver">Element parameter resolver (built-in id, GUID, or localized display name).</param>
    /// <param name="reader">Typed parameter value reader.</param>
    /// <param name="text">Model text factory.</param>
    public SetParametersHandler(
        ToolHandlerServices services,
        ElementParameterResolver resolver,
        ParameterReader reader,
        ModelTextFactory text)
        : base(services)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SetParametersTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetParametersRequest> RequestTypeInfo => ContractsJsonContext.Default.SetParametersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SetParametersResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSetParametersResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<SetParametersRequest> context)
    {
        ValidatedPlan plan = ResolveAndValidate(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 0,
            ModifyCount: plan.AffectedElementCount,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: plan.Summary);
    }

    /// <inheritdoc />
    protected override SetParametersResult Apply(WriteContext<SetParametersRequest> context)
    {
        Document document = context.Document.Document;
        ValidatedPlan plan = ResolveAndValidate(document, context.Request);

        bool hasWork = false;
        foreach (ResolvedParameterAssignment op in plan.Operations)
        {
            if (!IsAlreadyEqual(op.Slot.Parameter, op.Value))
            {
                hasWork = true;
                break;
            }
        }

        if (!hasWork)
        {
            return new SetParametersResult(
                plan.Operations.Count,
                AppliedCount: 0,
                UnchangedCount: plan.Operations.Count,
                plan.AffectedElementCount,
                plan.AffectedTypeInstanceCount);
        }

        int appliedCount = 0;
        int unchangedCount = 0;

        context.RunInChunks(plan.Operations, "BIMproxy: set parameters", chunk =>
        {
            foreach (ResolvedParameterAssignment op in chunk)
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                if (!ApplyAssignment(context, document, _reader, _text, op, out _, out _))
                {
                    unchangedCount++;
                    continue;
                }

                appliedCount++;
            }
        });

        return new SetParametersResult(
            plan.Operations.Count,
            appliedCount,
            unchangedCount,
            plan.AffectedElementCount,
            plan.AffectedTypeInstanceCount);
    }

    /// <summary>
    /// Writes one resolved assignment inside the open sub-transaction and records it (undo operation, modified element, before/after
    /// change): skips it when the model already holds the value. Shared by <c>set_parameters</c> and <c>apply_parameter_table</c>.
    /// </summary>
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="context">Write context.</param>
    /// <param name="document">Target document.</param>
    /// <param name="reader">Typed parameter reader.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="op">The resolved assignment.</param>
    /// <param name="before">Value before (display value when there is one), when written.</param>
    /// <param name="after">Value after, when written.</param>
    /// <returns>True when the value was written; false when it already was the value.</returns>
    internal static bool ApplyAssignment<TRequest>(
        WriteContext<TRequest> context,
        Document document,
        ParameterReader reader,
        ModelTextFactory text,
        ResolvedParameterAssignment op,
        out ParameterData? before,
        out ParameterData? after)
        where TRequest : WriteRequest
    {
        AssignmentWrite? write = WriteAssignment(context, document, reader, text, op);
        before = write?.Before;
        after = write?.After;
        if (write is null)
        {
            return false;
        }

        RecordAssignment(context, op, write.Value);
        return true;
    }

    /// <summary>
    /// Writes one resolved assignment without recording anything, so that a caller that rolls back a sub-transaction leaves no trace.
    /// Needs an open transaction. Returns null when the model already holds the value.
    /// </summary>
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="context">Write context (used to capture the undo operation, nothing is recorded).</param>
    /// <param name="document">Target document.</param>
    /// <param name="reader">Typed parameter reader.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="op">The resolved assignment.</param>
    /// <returns>What to record once the write is kept, or null when nothing was written.</returns>
    internal static AssignmentWrite? WriteAssignment<TRequest>(WriteContext<TRequest> context, Document document, ParameterReader reader, ModelTextFactory text, ResolvedParameterAssignment op)
        where TRequest : WriteRequest
    {
        Parameter parameter = op.Slot.Parameter;
        if (IsAlreadyEqual(parameter, op.Value))
        {
            return null;
        }

        ParameterData? beforeDisplay = ReadDisplayOrTyped(reader, text, document, parameter, !op.IsTypeParameter);
        ParameterData? beforeTyped = reader.Read(document, parameter, !op.IsTypeParameter).Value;
        UndoOperation? undo = context.CaptureUndoParameter(op.TargetElement, parameter, op.Slot.CanonicalId, op.IsTypeParameter);

        ApplySingleAssignment(op);

        ParameterData? afterDisplay = ReadDisplayOrTyped(reader, text, document, parameter, !op.IsTypeParameter);
        ParameterData? afterTyped = reader.Read(document, parameter, !op.IsTypeParameter).Value;

        bool sameDisplay = Equals(beforeDisplay, afterDisplay);
        return new AssignmentWrite(undo, op.TargetElement, op.Slot.CanonicalId, sameDisplay ? beforeTyped : beforeDisplay, sameDisplay ? afterTyped : afterDisplay);
    }

    /// <summary>Records a kept write: undo operation, modified element and before/after change.</summary>
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="context">Write context.</param>
    /// <param name="op">The resolved assignment.</param>
    /// <param name="write">The write returned by <see cref="WriteAssignment"/>.</param>
    internal static void RecordAssignment<TRequest>(WriteContext<TRequest> context, ResolvedParameterAssignment op, AssignmentWrite write)
        where TRequest : WriteRequest
    {
        if (write.Undo is not null)
        {
            context.RecordUndoOperation(write.Undo);
        }

        context.RecordModified(op.TargetElement);
        context.RecordChange(op.TargetElement.Id, op.Slot.CanonicalId, write.Before, write.After);
    }

    /// <summary>What a write leaves to record.</summary>
    /// <param name="Undo">Undo operation captured before the write.</param>
    /// <param name="Target">Element written.</param>
    /// <param name="Field">Canonical parameter id.</param>
    /// <param name="Before">Value before.</param>
    /// <param name="After">Value after.</param>
    internal readonly record struct AssignmentWrite(UndoOperation? Undo, Element Target, string Field, ParameterData? Before, ParameterData? After);

    private ValidatedPlan ResolveAndValidate(Document document, SetParametersRequest request)
    {
        ParameterWriteConverter.ValidateRequestEntries(request.Changes);

        var operations = new List<ResolvedParameterAssignment>(request.Changes.Count);
        var tally = new AffectedElementTally(document);

        for (int i = 0; i < request.Changes.Count; i++)
        {
            ResolvedParameterAssignment operation = ResolveEntry(_resolver, document, request.Changes[i], i);
            tally.Add(operation);
            operations.Add(operation);
        }

        string summary = ParameterWriteConverter.BuildPlanSummary(
            operations.Count,
            tally.DirectElementCount,
            tally.ModifiedTypeCount,
            tally.AffectedTypeInstanceCount);

        return new ValidatedPlan(
            operations,
            tally.AffectedElementCount,
            tally.AffectedTypeInstanceCount,
            summary);
    }

    /// <summary>
    /// Resolves one assignment against the model: element, parameter slot (instance first, then type), target element and the
    /// converted value. Shared by <c>set_parameters</c> and <c>apply_parameter_table</c> so that both validate and convert alike.
    /// </summary>
    /// <param name="resolver">Parameter resolver.</param>
    /// <param name="document">Target document.</param>
    /// <param name="entry">The assignment.</param>
    /// <param name="index">Index of the entry in the request, for the error details.</param>
    /// <param name="scope">Parameters of the element collected once by the caller, to resolve many names without collecting again; null to collect here.</param>
    /// <param name="ignoreReadOnly">True to convert the value of a read-only parameter instead of refusing it (the caller decides what to do with it).</param>
    /// <returns>The resolved assignment.</returns>
    internal static ResolvedParameterAssignment ResolveEntry(
        ElementParameterResolver resolver,
        Document document,
        ParameterChangeInput entry,
        int index,
        ParameterScope? scope = null,
        bool ignoreReadOnly = false)
    {
        Element? requestedElement = document.GetElement(new ElementId(entry.Id));
        if (requestedElement is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No element with the supplied id exists in the target document.",
                "Verify element ids with query_elements, get_element, or list_types before calling set_parameters.",
                ErrorDetails.Technical(
                    ("index", index.ToString(CultureInfo.InvariantCulture)),
                    ("elementId", entry.Id.ToString(CultureInfo.InvariantCulture))));
        }

        ElementType? associatedType = AssociatedTypeOf(document, requestedElement);

        List<ParameterSlot> resolvedSlots = scope is null
            ? resolver.ResolveRequested(requestedElement, associatedType, [entry.Parameter])
            : resolver.ResolveRequested(scope, [entry.Parameter]);
        ParameterSlot slot = resolvedSlots.FirstOrDefault(static s => s.IsInstance) ?? resolvedSlots[0];
        bool isTypeParameter = requestedElement is ElementType || !slot.IsInstance;
        Element targetElement = isTypeParameter
            ? (requestedElement as ElementType ?? associatedType!)
            : requestedElement;

        string? explicitUnit = entry.Unit?.Trim();
        ConvertedParameterValue converted = ConvertForParameter(document, entry, slot, explicitUnit, ignoreReadOnly);

        if (converted.StorageKind == ParameterStorageKind.ElementId && converted.ElementIdValue > 0)
        {
            if (document.GetElement(new ElementId(converted.ElementIdValue)) is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The referenced element id for parameter '{0}' does not exist in the document.",
                        slot.CanonicalId),
                    "Verify the referenced element id with list_levels, list_types, or query_elements, or pass -1 / null to clear.",
                    ErrorDetails.Technical(
                        ("index", index.ToString(CultureInfo.InvariantCulture)),
                        ("elementId", entry.Id.ToString(CultureInfo.InvariantCulture)),
                        ("parameter", slot.CanonicalId),
                        ("valueElementId", converted.ElementIdValue.ToString(CultureInfo.InvariantCulture))));
            }
        }

        return new ResolvedParameterAssignment(entry.Id, targetElement, slot, isTypeParameter, converted);
    }

    /// <summary>Gets the element type of an instance (null for a type or an element without one).</summary>
    /// <param name="document">The document.</param>
    /// <param name="element">The element.</param>
    /// <returns>The type, or null.</returns>
    internal static ElementType? AssociatedTypeOf(Document document, Element element)
    {
        if (element is ElementType)
        {
            return null;
        }

        ElementId typeId = element.GetTypeId();
        return typeId is not null && typeId != ElementId.InvalidElementId ? document.GetElement(typeId) as ElementType : null;
    }

    /// <summary>
    /// Gets the unit in which a double parameter is exported and written back by the table tools (metres, m2, m3, degrees, else the
    /// parameter's own unit), or null for a number without unit.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="parameter">A double parameter.</param>
    /// <returns>The unit, or null.</returns>
    internal static ForgeTypeId? ResolveTableUnit(Document document, Parameter parameter)
    {
        ForgeTypeId? dataType = parameter.Definition?.GetDataType();
        bool measurable = dataType is not null && !dataType.Empty() && UnitUtils.IsMeasurableSpec(dataType);
        return ResolveDefaultWriteUnit(document, parameter, dataType, measurable).Unit;
    }

    internal static ConvertedParameterValue ConvertForParameter(
        Document document,
        ParameterChangeInput entry,
        ParameterSlot slot,
        string? explicitUnit,
        bool ignoreReadOnly = false)
    {
        Parameter parameter = slot.Parameter;
        ParameterStorageKind storageKind = MapStorageType(parameter.StorageType);

        if (parameter.IsReadOnly && !ignoreReadOnly)
        {
            var readOnlyTarget = new ParameterTargetDescriptor(entry.Id, slot.CanonicalId, storageKind, IsReadOnly: true);
            return ParameterWriteConverter.Convert(readOnlyTarget, entry.Value, explicitUnit);
        }

        // Definition.GetDataType(): since Revit 2022.
        ForgeTypeId? dataType = parameter.Definition?.GetDataType();
        bool isBoolean = parameter.StorageType == StorageType.Integer
            && dataType is not null
            && dataType == SpecTypeId.Boolean.YesNo;

        if (parameter.StorageType != StorageType.Double)
        {
            var target = new ParameterTargetDescriptor(entry.Id, slot.CanonicalId, storageKind, IsReadOnly: false, IsBoolean: isBoolean);
            return ParameterWriteConverter.Convert(target, entry.Value, explicitUnit);
        }

        (ForgeTypeId? forgeUnit, ParameterSpecKind specKind, string? expectedUnitId, string? expectedUnitLabel) =
            ResolveWriteUnit(document, parameter, dataType, explicitUnit, entry.Id, slot.CanonicalId);

        var doubleTarget = new ParameterTargetDescriptor(
            entry.Id,
            slot.CanonicalId,
            ParameterStorageKind.RealNumber,
            IsReadOnly: false,
            IsBoolean: false,
            SpecKind: specKind,
            ExpectedUnitId: expectedUnitId,
            ExpectedUnitLabel: expectedUnitLabel);

        // UnitUtils.ConvertToInternalUnits(double, ForgeTypeId): since Revit 2014 (ForgeTypeId overload since 2021).
        Func<double, double>? convertAdapter = forgeUnit is not null
            ? v => UnitUtils.ConvertToInternalUnits(v, forgeUnit)
            : null;

        return ParameterWriteConverter.Convert(doubleTarget, entry.Value, explicitUnit, convertAdapter);
    }

    private static (ForgeTypeId? Unit, ParameterSpecKind SpecKind, string? ExpectedUnitId, string? ExpectedUnitLabel) ResolveWriteUnit(
        Document document,
        Parameter parameter,
        ForgeTypeId? dataType,
        string? explicitUnit,
        long elementId,
        string canonicalId)
    {
        bool isMeasurable = dataType is not null && !dataType.Empty() && UnitUtils.IsMeasurableSpec(dataType);
        (ForgeTypeId? defaultUnit, ParameterSpecKind defaultSpecKind, string? defaultLabel) =
            ResolveDefaultWriteUnit(document, parameter, dataType, isMeasurable);

        if (explicitUnit is null)
        {
            return (defaultUnit, defaultSpecKind, defaultUnit?.TypeId, defaultLabel);
        }

        if (!isMeasurable || dataType is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'unit' cannot be specified for unitless parameter '{0}'.", canonicalId),
                "Omit 'unit' for unitless numeric parameters.",
                ErrorDetails.Technical(
                    ("elementId", elementId.ToString(CultureInfo.InvariantCulture)),
                    ("parameter", canonicalId),
                    ("unit", explicitUnit)));
        }

        var requestedUnit = new ForgeTypeId(explicitUnit);
        if (!UnitUtils.IsUnit(requestedUnit) || !UnitUtils.IsValidUnit(dataType, requestedUnit))
        {
            string defaultHint = defaultUnit is not null
                ? string.Format(CultureInfo.InvariantCulture, " (for example '{0}')", defaultUnit.TypeId)
                : string.Empty;
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "The supplied 'unit' ForgeTypeId is not valid for parameter '{0}'.", canonicalId),
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Pass a valid ForgeTypeId unit for spec '{0}'{1}, or omit 'unit' to use the default SI unit.",
                    dataType.TypeId,
                    defaultHint),
                ErrorDetails.Technical(
                    ("elementId", elementId.ToString(CultureInfo.InvariantCulture)),
                    ("parameter", canonicalId),
                    ("unit", explicitUnit),
                    ("specTypeId", dataType.TypeId),
                    ("expectedUnit", defaultUnit?.TypeId ?? string.Empty)));
        }

        return (requestedUnit, defaultSpecKind, requestedUnit.TypeId, requestedUnit.TypeId);
    }

    internal static (ForgeTypeId? Unit, ParameterSpecKind SpecKind, string? Label) ResolveDefaultWriteUnit(
        Document document,
        Parameter parameter,
        ForgeTypeId? dataType,
        bool isMeasurable)
    {
        if (isMeasurable && dataType is not null)
        {
            if (dataType == SpecTypeId.Length && UnitUtils.IsValidUnit(dataType, UnitTypeId.Meters))
            {
                return (UnitTypeId.Meters, ParameterSpecKind.Length, "metres");
            }

            if (dataType == SpecTypeId.Area && UnitUtils.IsValidUnit(dataType, UnitTypeId.SquareMeters))
            {
                return (UnitTypeId.SquareMeters, ParameterSpecKind.Area, "square metres");
            }

            if (dataType == SpecTypeId.Volume && UnitUtils.IsValidUnit(dataType, UnitTypeId.CubicMeters))
            {
                return (UnitTypeId.CubicMeters, ParameterSpecKind.Volume, "cubic metres");
            }

            if (dataType == SpecTypeId.Angle && UnitUtils.IsValidUnit(dataType, UnitTypeId.Degrees))
            {
                return (UnitTypeId.Degrees, ParameterSpecKind.Angle, "degrees");
            }

            ForgeTypeId? parameterUnit = TryGetParameterUnitTypeId(parameter);
            if (parameterUnit is not null && !parameterUnit.Empty() && UnitUtils.IsUnit(parameterUnit))
            {
                return (parameterUnit, ParameterSpecKind.OtherMeasurable, parameterUnit.TypeId);
            }

            ForgeTypeId? formatUnit = TryGetDocumentFormatUnit(document, dataType);
            if (formatUnit is not null && !formatUnit.Empty() && UnitUtils.IsUnit(formatUnit))
            {
                return (formatUnit, ParameterSpecKind.OtherMeasurable, formatUnit.TypeId);
            }

            return (null, ParameterSpecKind.None, null);
        }

        ForgeTypeId? fallbackUnit = TryGetParameterUnitTypeId(parameter);
        if (fallbackUnit is not null && !fallbackUnit.Empty() && UnitUtils.IsUnit(fallbackUnit))
        {
            return (fallbackUnit, ParameterSpecKind.OtherMeasurable, fallbackUnit.TypeId);
        }

        return (null, ParameterSpecKind.None, null);
    }

    private static ForgeTypeId? TryGetParameterUnitTypeId(Parameter parameter)
    {
        try
        {
            return parameter.GetUnitTypeId();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit throws InvalidOperationException when the parameter is not quantified by a unit.
            return null;
        }
    }

    private static ForgeTypeId? TryGetDocumentFormatUnit(Document doc, ForgeTypeId specTypeId)
    {
        try
        {
            return doc.GetUnits().GetFormatOptions(specTypeId).GetUnitTypeId();
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Some measurable specs have no document-level FormatOptions entry.
            return null;
        }
    }

    private static List<long> CollectTypeInstanceIds(Document document, ElementType elementType)
    {
        var result = new List<long>();
        using var collector = new FilteredElementCollector(document);
        Category? category = elementType.Category;

        if (category is not null && category.Id != ElementId.InvalidElementId)
        {
            collector.OfCategoryId(category.Id).WhereElementIsNotElementType();
            foreach (Element candidate in collector)
            {
                if (candidate.GetTypeId() == elementType.Id)
                {
                    result.Add(RevitElements.ToInt64(candidate.Id));
                }
            }
        }
        else
        {
            collector
                .WhereElementIsNotElementType()
                .WherePasses(new ElementParameterFilter(
                    ParameterFilterRuleFactory.CreateEqualsRule(
                        new ElementId(BuiltInParameter.ELEM_TYPE_PARAM),
                        elementType.Id)));
            foreach (ElementId id in collector.ToElementIds())
            {
                result.Add(RevitElements.ToInt64(id));
            }
        }

        return result;
    }

    internal static bool IsAlreadyEqual(Parameter parameter, ConvertedParameterValue converted) => converted.StorageKind switch
    {
        ParameterStorageKind.Text => string.Equals(
            parameter.AsString() ?? string.Empty,
            converted.StringValue ?? string.Empty,
            StringComparison.Ordinal),
        ParameterStorageKind.WholeNumber => parameter.HasValue && parameter.AsInteger() == converted.IntValue,
        ParameterStorageKind.RealNumber => parameter.HasValue && Math.Abs(parameter.AsDouble() - converted.DoubleValue) <= InternalDoubleTolerance,
        ParameterStorageKind.ElementId => (parameter.HasValue && parameter.AsElementId() is { } currentId
            ? RevitElements.ToInt64(currentId)
            : -1L) == converted.ElementIdValue,
        _ => false,
    };

    private static void ApplySingleAssignment(ResolvedParameterAssignment op) =>
        ApplyValue(op.Slot.Parameter, op.Value, op.Slot.CanonicalId, op.RequestedElementId);

    /// <summary>Writes a converted value to a parameter, translating Revit refusals to structured errors. Needs an open transaction.</summary>
    /// <param name="parameter">Target parameter.</param>
    /// <param name="value">Converted value.</param>
    /// <param name="canonicalId">Canonical id of the parameter, for the messages.</param>
    /// <param name="requestedElementId">Id of the element the caller asked for, for the error details.</param>
    internal static void ApplyValue(Parameter parameter, ConvertedParameterValue value, string canonicalId, long requestedElementId)
    {
        bool ok;
        try
        {
            ok = value.StorageKind switch
            {
                ParameterStorageKind.Text => parameter.Set(value.StringValue ?? string.Empty),
                ParameterStorageKind.WholeNumber => parameter.Set(value.IntValue),
                ParameterStorageKind.RealNumber => parameter.Set(value.DoubleValue),
                ParameterStorageKind.ElementId => parameter.Set(
                    value.ElementIdValue < 0 ? ElementId.InvalidElementId : new ElementId(value.ElementIdValue)),
                _ => false,
            };
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Revit rejected the value for parameter '{0}'.", canonicalId),
                "Check that the value is within valid Revit constraints (for example positive dimensions or valid element reference) and retry.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Revit refused to modify parameter '{0}'.", canonicalId),
                "Check whether the parameter is driven by a constraint, formula, or read-only state and retry.",
                ex);
        }

        if (!ok)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Revit refused to assign the value to parameter '{0}'.", canonicalId),
                "Verify that the value is allowed for this parameter (for example positive length, valid enum value, or compatible element id) and retry.",
                ErrorDetails.Technical(
                    ("elementId", requestedElementId.ToString(CultureInfo.InvariantCulture)),
                    ("parameter", canonicalId)));
        }
    }

    private static ParameterData? ReadDisplayOrTyped(ParameterReader reader, ModelTextFactory text, Document document, Parameter parameter, bool isInstance)
    {
        if (parameter.StorageType == StorageType.String)
        {
            string? rawString = parameter.AsString();
            // String values are always FreeText so sensitive terms are aliased in Protected and masked in Strict mode.
            return rawString is null ? null : ParameterData.FromText(text.Create(rawString, DataClass.FreeText));
        }

        if (!parameter.HasValue)
        {
            return null;
        }

        string? formatted = parameter.AsValueString();
        if (!string.IsNullOrEmpty(formatted))
        {
            return ParameterData.FromText(text.Create(formatted, DataClass.Technical));
        }

        return reader.Read(document, parameter, isInstance).Value;
    }

    private static ParameterStorageKind MapStorageType(StorageType storageType) => storageType switch
    {
        StorageType.String => ParameterStorageKind.Text,
        StorageType.Integer => ParameterStorageKind.WholeNumber,
        StorageType.Double => ParameterStorageKind.RealNumber,
        StorageType.ElementId => ParameterStorageKind.ElementId,
        _ => ParameterStorageKind.None,
    };

    /// <summary>An assignment resolved against the model, ready to be applied.</summary>
    /// <param name="RequestedElementId">Id of the element the caller asked for.</param>
    /// <param name="TargetElement">Element that receives the value (the type for a type parameter).</param>
    /// <param name="Slot">Resolved parameter slot.</param>
    /// <param name="IsTypeParameter">True when the value goes to the element type.</param>
    /// <param name="Value">Converted value.</param>
    internal sealed record ResolvedParameterAssignment(
        long RequestedElementId,
        Element TargetElement,
        ParameterSlot Slot,
        bool IsTypeParameter,
        ConvertedParameterValue Value);

    /// <summary>Counts the elements a set of assignments touches, type parameters counting every instance of the type.</summary>
    internal sealed class AffectedElementTally
    {
        private readonly Document _document;
        private readonly HashSet<long> _directElementIds = [];
        private readonly HashSet<long> _modifiedTypeIds = [];
        private readonly HashSet<long> _affectedTypeInstanceIds = [];
        private readonly HashSet<long> _affectedElementIds = [];
        private readonly Dictionary<long, List<long>> _typeInstancesCache = [];

        /// <summary>Initializes a new instance.</summary>
        /// <param name="document">Target document.</param>
        public AffectedElementTally(Document document)
        {
            _document = document;
        }

        /// <summary>Gets the number of distinct elements directly modified.</summary>
        public int DirectElementCount => _directElementIds.Count;

        /// <summary>Gets the number of distinct element types modified.</summary>
        public int ModifiedTypeCount => _modifiedTypeIds.Count;

        /// <summary>Gets the number of distinct instances affected through type parameters.</summary>
        public int AffectedTypeInstanceCount => _affectedTypeInstanceIds.Count;

        /// <summary>Gets the total number of affected elements.</summary>
        public int AffectedElementCount => _affectedElementIds.Count;

        /// <summary>Adds one assignment.</summary>
        /// <param name="operation">The resolved assignment.</param>
        public void Add(ResolvedParameterAssignment operation)
        {
            long targetId = RevitElements.ToInt64(operation.TargetElement.Id);
            if (operation.IsTypeParameter && operation.TargetElement is ElementType elementType)
            {
                _ = _modifiedTypeIds.Add(targetId);
                if (!_typeInstancesCache.TryGetValue(targetId, out List<long>? instanceIds))
                {
                    instanceIds = CollectTypeInstanceIds(_document, elementType);
                    _typeInstancesCache[targetId] = instanceIds;
                }

                if (instanceIds.Count > 0)
                {
                    foreach (long instanceId in instanceIds)
                    {
                        _ = _affectedTypeInstanceIds.Add(instanceId);
                        _ = _affectedElementIds.Add(instanceId);
                    }
                }
                else
                {
                    _ = _affectedElementIds.Add(targetId);
                }
            }
            else
            {
                _ = _directElementIds.Add(targetId);
                _ = _affectedElementIds.Add(targetId);
            }
        }
    }

    private sealed record ValidatedPlan(
        List<ResolvedParameterAssignment> Operations,
        int AffectedElementCount,
        int AffectedTypeInstanceCount,
        string Summary);
}
