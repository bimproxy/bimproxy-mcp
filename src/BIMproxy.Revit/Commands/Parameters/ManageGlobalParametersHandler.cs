// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Parameters;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Parameters;

/// <summary>Handler for <c>manage_global_parameters</c> (parameters, Write): create, set, delete, associate and dissociate global parameters.</summary>
public sealed class ManageGlobalParametersHandler : RevitWriteHandler<ManageGlobalParametersRequest, ManageGlobalParametersResult>
{
    private const string Create = "create";
    private const string Set = "set";
    private const string Delete = "delete";
    private const string Associate = "associate";
    private const string Dissociate = "dissociate";

    private readonly ModelTextFactory _text;
    private readonly ElementParameterResolver _resolver;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="resolver">Element parameter resolver.</param>
    public ManageGlobalParametersHandler(ToolHandlerServices services, ModelTextFactory text, ElementParameterResolver resolver)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SharedAndGlobalParameterTools.ManageGlobal;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageGlobalParametersRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageGlobalParametersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageGlobalParametersResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageGlobalParametersResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageGlobalParametersRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: prepared.Operation == Create ? 1 : 0,
            ModifyCount: prepared.Operation is Set or Associate or Dissociate ? 1 : 0,
            DeleteCount: prepared.Operation == Delete ? 1 : 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: prepared.Operation switch
            {
                Create => "Create a global parameter.",
                Set => "Change the value or formula of a global parameter.",
                Delete => "Delete a global parameter.",
                Associate => "Associate an element parameter with a global parameter.",
                _ => "Dissociate an element parameter from its global parameter.",
            },
            AlwaysConfirm: prepared.Operation == Delete);
    }

    /// <inheritdoc />
    protected override ManageGlobalParametersResult Apply(WriteContext<ManageGlobalParametersRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        try
        {
            return prepared.Operation switch
            {
                Create => ApplyCreate(context, document, prepared),
                Set => ApplySet(context, prepared),
                Delete => ApplyDelete(context, document, prepared),
                _ => ApplyAssociation(context, prepared),
            };
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(prepared.Operation, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Refused(prepared.Operation, ex);
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageGlobalParametersRequest> context, WriteChangeSnapshot changes) =>
        !context.IsDryRun && context.Request.Operation == Delete
            ? UndoAvailability.Unavailable(DeleteElementsHandler.DeletionsUndoReason)
            : base.BuildUndoHook(context, changes);

    private static BimproxyException Refused(string operation, Exception ex) =>
        new(
            ErrorCodes.InvalidArguments,
            "Revit refused to " + operation + " this global parameter.",
            "Check the data type, the value or formula (a formula cannot use a type that does not fit), and that the parameter types match for an association.",
            ex);

    private ManageGlobalParametersResult ApplyCreate(WriteContext<ManageGlobalParametersRequest> context, Document document, Prepared prepared)
    {
        ManageGlobalParametersRequest request = context.Request;
        ForgeTypeId dataType = ParameterDefinitionSupport.DataTypeId(prepared.DataType!);
        GlobalParameter created = context.Transaction("BIMproxy: create global parameter", () =>
        {
            // GlobalParameter.Create(Document, string, ForgeTypeId): since Revit 2022.
            GlobalParameter parameter = GlobalParameter.Create(document, prepared.Name!, dataType);
            if (!string.IsNullOrEmpty(request.Formula))
            {
                SetFormula(parameter, request.Formula!);
            }
            else if (request.Value is { } value)
            {
                parameter.SetValue(ParameterDefinitionSupport.ToParameterValue(value, dataType));
            }

            return parameter;
        });

        context.RecordCreated(created);
        return Result(Create, created, null);
    }

    private ManageGlobalParametersResult ApplySet(WriteContext<ManageGlobalParametersRequest> context, Prepared prepared)
    {
        ManageGlobalParametersRequest request = context.Request;
        GlobalParameter parameter = prepared.Global!;
        ForgeTypeId dataType = parameter.GetDefinition().GetDataType();
        string? valueBefore = ParameterDefinitionSupport.DisplayValue(parameter.GetValue(), dataType);
        string formulaBefore = parameter.GetFormula() ?? string.Empty;

        // The value first, then the formula: undo restores them in reverse order (formula, then value).
        UndoOperation? valueOp = ParameterDefinitionSupport.CaptureGlobalValue(parameter);
        if (valueOp is not null)
        {
            context.RecordUndoOperation(valueOp);
        }

        context.RecordUndoOperation(ParameterDefinitionSupport.CaptureGlobalFormula(parameter));
        context.Transaction("BIMproxy: set global parameter", () =>
        {
            if (request.Formula is not null)
            {
                if (request.Formula.Length == 0)
                {
                    parameter.SetFormula(string.Empty);
                }
                else
                {
                    SetFormula(parameter, request.Formula);
                }
            }

            if (request.Value is { } value)
            {
                parameter.SetValue(ParameterDefinitionSupport.ToParameterValue(value, dataType));
            }
        });

        context.RecordModified(parameter);
        bool isText = ParameterDefinitionSupport.DataTypeName(dataType) == "text";
        string? valueAfter = ParameterDefinitionSupport.DisplayValue(parameter.GetValue(), dataType);
        if (!string.Equals(valueBefore, valueAfter, StringComparison.Ordinal))
        {
            context.RecordChange(
                parameter.Id,
                "value",
                valueBefore is null ? null : ParameterData.FromText(_text.Create(valueBefore, isText ? DataClass.FreeText : DataClass.Technical)),
                valueAfter is null ? null : ParameterData.FromText(_text.Create(valueAfter, isText ? DataClass.FreeText : DataClass.Technical)));
        }

        string formulaAfter = parameter.GetFormula() ?? string.Empty;
        if (!string.Equals(formulaBefore, formulaAfter, StringComparison.Ordinal))
        {
            context.RecordChange(
                parameter.Id,
                "formula",
                ParameterData.FromText(_text.Create(formulaBefore, DataClass.Technical)),
                ParameterData.FromText(_text.Create(formulaAfter, DataClass.Technical)));
        }

        return Result(Set, parameter, null);
    }

    private ManageGlobalParametersResult ApplyDelete(WriteContext<ManageGlobalParametersRequest> context, Document document, Prepared prepared)
    {
        GlobalParameter parameter = prepared.Global!;
        ManageGlobalParametersResult result = Result(Delete, parameter, null) with { GlobalParameter = null };
        ElementId id = parameter.Id;
        context.Transaction("BIMproxy: delete global parameter", () =>
        {
            _ = document.Delete(id);
        });

        return result;
    }

    private ManageGlobalParametersResult ApplyAssociation(WriteContext<ManageGlobalParametersRequest> context, Prepared prepared)
    {
        Element owner = prepared.Owner!;
        ParameterSlot slot = prepared.Slot!;
        Parameter parameter = slot.Parameter;

        // Parameter.GetAssociatedGlobalParameter / AssociateWithGlobalParameter / DissociateFromGlobalParameter: since Revit 2016.
        ElementId current = parameter.GetAssociatedGlobalParameter();
        if (prepared.Operation == Associate)
        {
            if (current != ElementId.InvalidElementId)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This parameter is already associated with a global parameter.",
                    "Dissociate it first, then associate it with the other one.");
            }

            if (parameter.IsReadOnly)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "This parameter is read-only.", "Pick a parameter that can be edited.");
            }

            // The parameter takes the value of the global parameter: its own value is restored on undo, after the dissociation.
            context.RecordUndoParameter(owner, parameter, slot.CanonicalId, owner is ElementType);
            context.RecordUndoOperation(ParameterDefinitionSupport.CaptureAssociation(owner, slot.CanonicalId, current));
            context.Transaction("BIMproxy: associate parameter", () => parameter.AssociateWithGlobalParameter(prepared.Global!.Id));
            context.RecordModified(owner);
            return Result(Associate, prepared.Global!, owner);
        }

        if (current == ElementId.InvalidElementId)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This parameter is not associated with a global parameter.", "Nothing to dissociate.");
        }

        GlobalParameter previous = (GlobalParameter)owner.Document.GetElement(current);
        context.RecordUndoOperation(ParameterDefinitionSupport.CaptureAssociation(owner, slot.CanonicalId, current));
        context.Transaction("BIMproxy: dissociate parameter", () => parameter.DissociateFromGlobalParameter());
        context.RecordModified(owner);
        return Result(Dissociate, previous, owner);
    }

    private static void SetFormula(GlobalParameter parameter, string formula)
    {
        if (!parameter.IsValidFormula(formula))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This formula is not valid for the global parameter.",
                "Use the names of other global parameters and numbers, with + - * / and functions such as if(); the result must fit the data type.");
        }

        parameter.SetFormula(formula);
    }

    private ManageGlobalParametersResult Result(string operation, GlobalParameter parameter, Element? target)
    {
        ForgeTypeId dataType = parameter.GetDefinition().GetDataType();
        string? value = ParameterDefinitionSupport.DisplayValue(parameter.GetValue(), dataType);
        string? formula = parameter.GetFormula();
        bool isText = ParameterDefinitionSupport.DataTypeName(dataType) == "text";
        return new ManageGlobalParametersResult(
            operation,
            RevitElements.ToRef(parameter),
            _text.Create(parameter.Name, DataClass.Technical),
            value is null ? null : _text.Create(value, isText ? DataClass.FreeText : DataClass.Technical),
            string.IsNullOrEmpty(formula) ? null : _text.Create(formula, DataClass.Technical),
            target is null ? null : RevitElements.ToRef(target));
    }

    private Prepared Prepare(Document document, ManageGlobalParametersRequest request)
    {
        string operation = request.Operation;
        if (operation is not (Create or Set or Delete or Associate or Dissociate))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is not supported.", "Use create, set, delete, associate or dissociate.");
        }

        // GlobalParametersManager.AreGlobalParametersAllowed / IsUniqueName / FindByName: since Revit 2016.
        if (!GlobalParametersManager.AreGlobalParametersAllowed(document))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This document does not allow global parameters.", "Global parameters exist in project documents only.");
        }

        if (operation == Create)
        {
            string name = ParameterDefinitionRules.ValidateName(request.Name);
            string dataType = ParameterDefinitionRules.ValidateDataType(request.DataType, ParameterVocabulary.GlobalDataTypes);
            if (!GlobalParametersManager.IsUniqueName(document, name))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A global parameter with this name already exists.", "Pick another name, or use 'set' to change it.");
            }

            RequireOneOf(request);
            return new Prepared(operation, name, dataType, null, null, null);
        }

        // 'dissociate' needs no global parameter: the one the parameter is associated with is read from the parameter itself.
        GlobalParameter? global = operation == Dissociate && request.GlobalParameterId is not > 0 && string.IsNullOrWhiteSpace(request.Name)
            ? null
            : FindGlobal(document, request);
        if (operation == Delete)
        {
            return new Prepared(operation, null, null, global, null, null);
        }

        if (operation == Set)
        {
            if (request.Value is null && request.Formula is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'set' needs a 'value' or a 'formula'.", "Pass the new value, or a formula (an empty string removes the formula).");
            }

            RequireOneOf(request);
            return new Prepared(operation, null, null, global, null, null);
        }

        if (request.ElementId is not > 0 || string.IsNullOrWhiteSpace(request.Parameter))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + operation + "' needs 'elementId' and 'parameter'.",
                "Pass the element that owns the parameter and the parameter, for example 'WALL_USER_HEIGHT_PARAM' on a wall.");
        }

        Element owner = document.GetElement(new ElementId(request.ElementId.Value))
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'elementId' is not an element of this document.", "Call query_elements to find the element.");
        List<ParameterSlot> slots = _resolver.ResolveRequested(owner, elementType: null, [request.Parameter!]);
        return new Prepared(operation, null, null, global, owner, slots[0]);
    }

    private static void RequireOneOf(ManageGlobalParametersRequest request)
    {
        if (!string.IsNullOrEmpty(request.Formula) && request.Value is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A parameter has a value or a formula, not both.", "Pass 'value' or 'formula'.");
        }
    }

    private static GlobalParameter FindGlobal(Document document, ManageGlobalParametersRequest request)
    {
        ElementId id = ElementId.InvalidElementId;
        if (request.GlobalParameterId is > 0)
        {
            id = new ElementId(request.GlobalParameterId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(request.Name))
        {
            id = GlobalParametersManager.FindByName(document, request.Name!.Trim());
        }

        if (id == ElementId.InvalidElementId || document.GetElement(id) is not GlobalParameter global)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No global parameter matches 'name' or 'globalParameterId'.",
                "Call list_parameter_definitions with kind 'global'.");
        }

        return global;
    }

    private sealed record Prepared(
        string Operation,
        string? Name,
        string? DataType,
        GlobalParameter? Global,
        Element? Owner,
        ParameterSlot? Slot);
}
