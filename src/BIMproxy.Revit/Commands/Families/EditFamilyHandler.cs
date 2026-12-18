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
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Families;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Architecture;
using BIMproxy.Revit.Commands.Parameters;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>
/// Handler for <c>edit_family</c> (families, Write): the family editor. Every change goes through the write pipeline of the
/// family document it targets (dry run, policy, undo record, audit); 'open' targets the project and opens a loaded family.
/// </summary>
public sealed class EditFamilyHandler : RevitWriteHandler<EditFamilyRequest, EditFamilyResult>
{
    private readonly ModelTextFactory _text;
    private readonly ElementParameterResolver _resolver;
    private string? _undoBlocked;

    /// <summary>Initializes a new instance.</summary>
    public EditFamilyHandler(ToolHandlerServices services, ModelTextFactory text, ElementParameterResolver resolver)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => EditFamilyTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<EditFamilyRequest> RequestTypeInfo => ContractsJsonContext.Default.EditFamilyRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<EditFamilyResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultEditFamilyResult;

    /// <inheritdoc />
    protected override bool UsesTransactionGroup(WriteContext<EditFamilyRequest> context) =>
        context.Request.Operation is not (FamilyEditOperations.Open or FamilyEditOperations.NewFamily);

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecordFor(WriteContext<EditFamilyRequest> context) => _undoBlocked is null;

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<EditFamilyRequest> context, WriteChangeSnapshot changes) =>
        !context.IsDryRun && _undoBlocked is { } reason ? UndoAvailability.Unavailable(reason) : base.BuildUndoHook(context, changes);

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<EditFamilyRequest> context)
    {
        EditFamilyRequest request = context.Request;
        Document document = context.Document.Document;
        CheckDocument(document, request.Operation, context.IsInBatch);
        switch (request.Operation)
        {
            case FamilyEditOperations.List:
                return Plan(0, 0, 0, "List the family parameters, types, forms and reference planes.");
            case FamilyEditOperations.Open:
                _ = OpenableFamily(document, request.FamilyId);
                return Plan(0, 0, 0, "Open a loaded family for editing.");
            case FamilyEditOperations.NewFamily:
                _ = TemplateFile(context);
                return Plan(0, 0, 0, "Create a family document from a family template.");
            case FamilyEditOperations.AddParameter:
                _ = PrepareNewParameter(document.FamilyManager, request);
                return Plan(1, 0, 0, "Add a family parameter.");
            case FamilyEditOperations.SetParameter:
                PrepareSetParameter(document.FamilyManager, request);
                return Plan(0, 1, 0, "Change a family parameter.");
            case FamilyEditOperations.RemoveParameter:
                FamilyParameter removed = Removable(document.FamilyManager, request.Name);
                return Plan(0, 0, 1, "Remove a family parameter; its values, formulas that use it and its associations go with it.", alwaysConfirm: IsUsed(document.FamilyManager, removed));
            case FamilyEditOperations.AddType:
                _ = NewTypeName(document.FamilyManager, request.TypeName);
                return Plan(1, 0, 0, "Add a family type.");
            case FamilyEditOperations.RenameType:
                _ = PrepareRenameType(document.FamilyManager, request);
                return Plan(0, 1, 0, "Rename a family type.");
            case FamilyEditOperations.DeleteType:
                _ = DeletableType(document.FamilyManager, request.TypeName);
                return Plan(0, 0, 1, "Delete a family type.");
            case FamilyEditOperations.AddForm:
                _ = PrepareForm(document, request);
                return Plan(1, 0, 0, "Add a " + (request.Void == true ? "void " : "solid ") + request.Form + ".");
            case FamilyEditOperations.AddReferencePlane:
                _ = PreparePlane(document, request);
                return Plan(1, 0, 0, "Add a reference plane.");
            case FamilyEditOperations.AddDimension:
                return Plan(1, 0, 0, PrepareDimension(document, request).Label is null ? "Add a dimension." : "Add a labelled dimension.");
            case FamilyEditOperations.Associate:
                _ = PrepareAssociation(document, request);
                return Plan(0, 1, 0, "Associate an element parameter with a family parameter.");
            case FamilyEditOperations.AddAlignment:
                _ = PrepareAlignment(document, request);
                return Plan(1, 0, 0, "Lock a face of a form on a reference plane.");
            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override EditFamilyResult Apply(WriteContext<EditFamilyRequest> context)
    {
        EditFamilyRequest request = context.Request;
        Document document = context.Document.Document;
        _undoBlocked = null;
        return request.Operation switch
        {
            FamilyEditOperations.List => List(context, document),
            FamilyEditOperations.Open => Open(context, document),
            FamilyEditOperations.NewFamily => NewFamily(context, document),
            FamilyEditOperations.AddAlignment => AddAlignment(context, document),
            FamilyEditOperations.AddParameter => AddParameter(context, document),
            FamilyEditOperations.SetParameter => SetParameter(context, document),
            FamilyEditOperations.RemoveParameter => RemoveParameter(context, document),
            FamilyEditOperations.AddType => AddType(context, document),
            FamilyEditOperations.RenameType => RenameType(context, document),
            FamilyEditOperations.DeleteType => DeleteType(context, document),
            FamilyEditOperations.AddForm => AddForm(context, document),
            FamilyEditOperations.AddReferencePlane => AddReferencePlane(context, document),
            FamilyEditOperations.AddDimension => AddDimension(context, document),
            FamilyEditOperations.Associate => Associate(context, document),
            _ => throw UnknownOperation(),
        };
    }

    private static WritePlan Plan(int create, int modify, int delete, string summary, bool alwaysConfirm = false) =>
        new(create, modify, delete, DeletedElementKinds.None, summary, AlwaysConfirm: alwaysConfirm);

    private static BimproxyException UnknownOperation() =>
        new(ErrorCodes.InvalidArguments, "Unknown 'operation'.", "Use list, open, new_family, add_parameter, set_parameter, remove_parameter, add_type, rename_type, delete_type, add_form, add_reference_plane, add_dimension, add_alignment or associate.");

    private static void CheckDocument(Document document, string operation, bool inBatch)
    {
        if (operation == FamilyEditOperations.NewFamily)
        {
            if (inBatch)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'new_family' cannot run inside execute_batch.", "Call edit_family 'new_family' directly.");
            }

            return;
        }

        if (operation == FamilyEditOperations.Open)
        {
            if (document.IsFamilyDocument)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'open' opens a family loaded in a project: the target is a family document.",
                    "Target the project that holds the family, or edit this family document directly with its documentId.");
            }

            if (inBatch)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'open' cannot run inside execute_batch.", "Call edit_family 'open' directly.");
            }

            return;
        }

        if (!document.IsFamilyDocument)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This operation edits a family document: the target is a project.",
                "Open the family first (edit_family 'open' with 'familyId', or open_document with an .rfa) and pass its documentId.");
        }
    }

    private EditFamilyResult List(WriteContext<EditFamilyRequest> context, Document document)
    {
        FamilyManager manager = document.FamilyManager;
        var parameters = new List<FamilyParameterInfo>();
        foreach (FamilyParameter parameter in manager.Parameters)
        {
            parameters.Add(Describe(manager, parameter));
        }

        parameters.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name.Value, b.Name.Value));

        var forms = new List<FamilyFormInfo>();
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (GenericForm form in collector.OfClass(typeof(GenericForm)).Cast<GenericForm>())
            {
                forms.Add(new FamilyFormInfo(RevitElements.ToRef(form), FormKind(form), form.IsSolid));
            }
        }

        var planes = new List<FamilyPlaneInfo>();
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (ReferencePlane plane in collector.OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>())
            {
                planes.Add(new FamilyPlaneInfo(RevitElements.ToRef(plane), _text.Create(plane.Name ?? string.Empty, DataClass.Technical)));
            }
        }

        if (parameters.Count > EditFamilyTool.MaxListed || forms.Count > EditFamilyTool.MaxListed || planes.Count > EditFamilyTool.MaxListed)
        {
            context.Warn("list_cut", "The family has more than 500 parameters, forms or reference planes: the lists are cut.");
        }

        return Result(
            context,
            document,
            parameters.Take(EditFamilyTool.MaxListed).ToList(),
            forms.Take(EditFamilyTool.MaxListed).ToList(),
            planes.Take(EditFamilyTool.MaxListed).ToList());
    }

    private EditFamilyResult Open(WriteContext<EditFamilyRequest> context, Document document)
    {
        Family family = OpenableFamily(document, context.Request.FamilyId);
        string? category = family.FamilyCategory?.BuiltInCategory.ToString();
        if (context.IsDryRun)
        {
            return new EditFamilyResult(FamilyEditOperations.Open, null, _text.Create(family.Name + FamilyFileSupport.Extension, DataClass.FilePath, Aliases.File), category, RevitElements.ToRef(family), [], [], null, null, null);
        }

        Document opened;
        try
        {
            opened = document.EditFamily(family);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit cannot open this family for editing now: " + RevitMessage.Of(ex),
                "Look for it in list_documents and use its documentId, or close it with close_document first.",
                ex);
        }

        context.Warn(
            "family_open",
            "The family is open for editing in memory (not shown in Revit). Edit it with its documentId, then reload it with load_family 'familyDocumentId' (overwrite, confirm) or close it with close_document.");
        return new EditFamilyResult(
            FamilyEditOperations.Open,
            DocumentResolver.GetId(opened),
            _text.Create(opened.Title, DataClass.FilePath, Aliases.File),
            category,
            RevitElements.ToRef(family),
            [],
            TypeTexts(opened.FamilyManager),
            CurrentType(opened.FamilyManager),
            null,
            null);
    }

    private EditFamilyResult AddParameter(WriteContext<EditFamilyRequest> context, Document document)
    {
        EditFamilyRequest request = context.Request;
        FamilyManager manager = document.FamilyManager;
        NewParameter prepared = PrepareNewParameter(manager, request);
        if (context.IsDryRun)
        {
            return Result(context, document, [], null, null);
        }

        FamilyParameter created = context.Transaction("BIMproxy: add family parameter", () =>
        {
            FamilyParameter parameter = manager.AddParameter(prepared.Name, prepared.Group, prepared.Spec, prepared.Instance);
            ApplyFormulaAndValue(manager, parameter, request);
            return parameter;
        });

        // A parameter that is no element of its own is removed by name on undo.
        if (document.GetElement(created.Id) is null)
        {
            RecordStep(context, document.OwnerFamily, new FamilyUndoStep(FamilyUndoActions.RemoveParameter, prepared.Name));
        }

        context.RecordModified(document.OwnerFamily);
        return Result(context, document, [Describe(manager, created)], null, null);
    }

    private EditFamilyResult SetParameter(WriteContext<EditFamilyRequest> context, Document document)
    {
        EditFamilyRequest request = context.Request;
        FamilyManager manager = document.FamilyManager;
        FamilyParameter parameter = PrepareSetParameter(manager, request);
        if (context.IsDryRun)
        {
            return Result(context, document, [Describe(manager, parameter)], null, null);
        }

        string name = parameter.Definition.Name;
        Family owner = document.OwnerFamily;
        FamilyType? valueType = request.Value is null ? null : ValueType(manager, request.TypeName);
        string? valueBefore = valueType is null ? null : FamilyEditSupport.DisplayValue(valueType, parameter);
        string formulaBefore = parameter.Formula ?? string.Empty;
        if (request.Instance is { } instance && instance != parameter.IsInstance)
        {
            RecordStep(context, owner, new FamilyUndoStep(FamilyUndoActions.Scope, name, Instance: parameter.IsInstance));
        }

        if (request.Formula is not null)
        {
            RecordStep(context, owner, new FamilyUndoStep(FamilyUndoActions.Formula, name, Name: formulaBefore));
        }

        if (valueType is not null)
        {
            RecordStep(context, owner, FamilyEditSupport.CaptureValue(valueType, parameter, name));
        }

        string? newName = string.IsNullOrWhiteSpace(request.NewName) ? null : request.NewName!.Trim();
        if (newName is not null)
        {
            RecordStep(context, owner, new FamilyUndoStep(FamilyUndoActions.RenameParameter, newName, Name: name));
        }

        context.Transaction("BIMproxy: change family parameter", () =>
        {
            if (request.Instance is { } scope && scope != parameter.IsInstance)
            {
                Refusal(() =>
                {
                    if (scope)
                    {
                        manager.MakeInstance(parameter);
                    }
                    else
                    {
                        manager.MakeType(parameter);
                    }
                }, "Revit refused to change the parameter between instance and type.", "A parameter used by a label or a formula of the other kind may not change; check edit_family 'list'.");
            }

            if (request.Formula is not null)
            {
                SetFormula(manager, parameter, request.Formula);
            }

            if (valueType is not null)
            {
                FamilyEditSupport.InType(manager, valueType, () => FamilyEditSupport.SetValue(manager, parameter, request.Value!.Value));
            }

            if (newName is not null)
            {
                Refusal(() => manager.RenameParameter(parameter, newName), "Revit refused the new name of the parameter.", "Shared parameters keep their name; check that no other parameter has it.");
            }
        });

        bool text = FamilyEditSupport.IsText(parameter);
        if (valueType is not null)
        {
            string? after = FamilyEditSupport.DisplayValue(valueType, parameter);
            context.RecordChange(owner.Id, "parameter.value", Data(valueBefore, text), Data(after, text));
        }

        if (request.Formula is not null)
        {
            context.RecordChange(owner.Id, "parameter.formula", Data(formulaBefore, false), Data(parameter.Formula ?? string.Empty, false));
        }

        if (newName is not null)
        {
            context.RecordChange(owner.Id, "parameter.name", Data(name, false), Data(newName, false));
        }

        context.RecordModified(owner);
        return Result(context, document, [Describe(manager, parameter)], null, null);
    }

    private EditFamilyResult RemoveParameter(WriteContext<EditFamilyRequest> context, Document document)
    {
        FamilyManager manager = document.FamilyManager;
        FamilyParameter parameter = Removable(manager, context.Request.Name);
        if (!context.IsDryRun)
        {
            if (parameter.IsShared)
            {
                _undoBlocked = "a removed shared parameter is restored with Ctrl+Z in Revit";
            }
            else
            {
                // Revit drops the formulas that use the parameter: they go back after the parameter itself.
                string name = parameter.Definition.Name;
                foreach (FamilyParameter other in manager.Parameters)
                {
                    if (other.Formula is { Length: > 0 } formula && formula.Contains(name, StringComparison.Ordinal) && !other.Id.Equals(parameter.Id))
                    {
                        RecordStep(context, document.OwnerFamily, new FamilyUndoStep(FamilyUndoActions.Formula, other.Definition.Name, Name: formula));
                    }
                }

                RecordStep(context, document.OwnerFamily, FamilyEditSupport.CaptureParameter(document, manager, parameter));
            }

            context.Transaction("BIMproxy: remove family parameter", () =>
                Refusal(() => manager.RemoveParameter(parameter), "Revit refused to remove this parameter.", "Built-in parameters cannot be removed."));
            context.RecordModified(document.OwnerFamily);
        }

        return Result(context, document, [], null, null);
    }

    private EditFamilyResult AddType(WriteContext<EditFamilyRequest> context, Document document)
    {
        FamilyManager manager = document.FamilyManager;
        string name = NewTypeName(manager, context.Request.TypeName);
        if (!context.IsDryRun)
        {
            RecordStep(context, document.OwnerFamily, new FamilyUndoStep(FamilyUndoActions.DeleteType, Type: name, Name: manager.CurrentType?.Name));
            context.Transaction("BIMproxy: add family type", () => _ = manager.NewType(name));
            context.RecordModified(document.OwnerFamily);
        }

        return Result(context, document, [], null, null);
    }

    private EditFamilyResult RenameType(WriteContext<EditFamilyRequest> context, Document document)
    {
        FamilyManager manager = document.FamilyManager;
        (FamilyType type, string newName) = PrepareRenameType(manager, context.Request);
        if (!context.IsDryRun)
        {
            string oldName = type.Name;
            RecordStep(context, document.OwnerFamily, new FamilyUndoStep(FamilyUndoActions.RenameType, Type: newName, Name: oldName));
            context.Transaction("BIMproxy: rename family type", () => FamilyEditSupport.InType(manager, type, () => manager.RenameCurrentType(newName)));
            context.RecordChange(document.OwnerFamily.Id, "type.name", Data(oldName, false), Data(newName, false));
            context.RecordModified(document.OwnerFamily);
        }

        return Result(context, document, [], null, null);
    }

    private EditFamilyResult DeleteType(WriteContext<EditFamilyRequest> context, Document document)
    {
        FamilyManager manager = document.FamilyManager;
        FamilyType type = DeletableType(manager, context.Request.TypeName);
        if (!context.IsDryRun)
        {
            string? current = manager.CurrentType?.Name;
            RecordStep(context, document.OwnerFamily, FamilyEditSupport.CaptureType(manager, type));
            context.Transaction("BIMproxy: delete family type", () =>
            {
                manager.CurrentType = type;
                manager.DeleteCurrentType();
                if (current is not null && FamilyEditSupport.TryFindType(manager, current) is { } previous)
                {
                    manager.CurrentType = previous;
                }
            });
            context.RecordModified(document.OwnerFamily);
        }

        return Result(context, document, [], null, null);
    }

    private EditFamilyResult AddForm(WriteContext<EditFamilyRequest> context, Document document)
    {
        EditFamilyRequest request = context.Request;
        FormPlan plan = PrepareForm(document, request);
        if (context.IsDryRun)
        {
            return Result(context, document, [], null, null);
        }

        bool solid = request.Void != true;
        GenericForm form = context.Transaction("BIMproxy: add family form", () => Refusal<GenericForm>(
            () =>
            {
                SketchPlane sketch = SketchPlane.Create(document, plan.Plane);
                Autodesk.Revit.Creation.FamilyItemFactory create = document.FamilyCreate;
                switch (request.Form)
                {
                    case "extrusion":
                        Extrusion extrusion = create.NewExtrusion(solid, plan.Profile, sketch, plan.End);
                        if (plan.Start != 0)
                        {
                            extrusion.StartOffset = plan.Start;
                            extrusion.EndOffset = plan.End;
                        }

                        return extrusion;
                    case "blend":
                        return create.NewBlend(solid, plan.Profile.get_Item(0), plan.Top!, sketch);
                    case "revolution":
                        return create.NewRevolution(solid, plan.Profile, sketch, plan.Axis!, plan.Start, plan.End);
                    default:
                        SweepProfile profile = document.Application.Create.NewCurveLoopsProfile(plan.Profile);
                        return create.NewSweep(solid, plan.Path!, sketch, profile, 0, ProfilePlaneLocation.Start);
                }
            },
            "Revit could not make this form.",
            "Check the profile (closed, not crossing itself or the revolution axis) and that this kind of family accepts forms."));
        context.RecordCreated(form);
        return Result(context, document, [], null, null, RevitElements.ToRef(form));
    }

    private EditFamilyResult AddReferencePlane(WriteContext<EditFamilyRequest> context, Document document)
    {
        EditFamilyRequest request = context.Request;
        PlanePlan plan = PreparePlane(document, request);
        if (context.IsDryRun)
        {
            return Result(context, document, [], null, null);
        }

        ReferencePlane created = context.Transaction("BIMproxy: add reference plane", () =>
        {
            ReferencePlane plane = document.FamilyCreate.NewReferencePlane(plan.Bubble, plan.Free, plan.Cut, plan.View);
            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                plane.Name = request.Name!.Trim();
            }

            return plane;
        });
        context.RecordCreated(created);
        return Result(context, document, [], null, null, RevitElements.ToRef(created));
    }

    private EditFamilyResult AddDimension(WriteContext<EditFamilyRequest> context, Document document)
    {
        DimensionPlan plan = PrepareDimension(document, context.Request);
        if (context.IsDryRun)
        {
            return Result(context, document, [], null, null);
        }

        Dimension created = context.Transaction("BIMproxy: add family dimension", () =>
        {
            var references = new ReferenceArray();
            foreach (ReferencePlane plane in plan.Planes)
            {
                references.Append(plane.GetReference());
            }

            Dimension dimension = Refusal(
                () => document.FamilyCreate.NewLinearDimension(plan.View, plan.Line, references),
                "Revit could not dimension these reference planes in this view.",
                "Pass parallel reference planes that show as lines in the view ('viewId').");
            if (plan.Label is { } label)
            {
                Refusal(
                    () => dimension.FamilyLabel = label,
                    "Revit refused this label on the dimension.",
                    "Label with a family length parameter; a dimension of several segments cannot take a reporting parameter.");
            }

            return dimension;
        });
        context.RecordCreated(created);
        IReadOnlyList<FamilyParameterInfo> parameters = plan.Label is null ? [] : [Describe(document.FamilyManager, plan.Label)];
        return Result(context, document, parameters, null, null, RevitElements.ToRef(created));
    }

    private EditFamilyResult Associate(WriteContext<EditFamilyRequest> context, Document document)
    {
        FamilyManager manager = document.FamilyManager;
        Association plan = PrepareAssociation(document, context.Request);
        if (!context.IsDryRun)
        {
            FamilyParameter? previous = manager.GetAssociatedFamilyParameter(plan.Parameter);
            RecordStep(context, plan.Element, new FamilyUndoStep(FamilyUndoActions.Associate, plan.Key, Name: previous?.Definition?.Name ?? string.Empty));
            context.Transaction("BIMproxy: associate family parameter", () => Refusal(
                () => manager.AssociateElementParameterToFamilyParameter(plan.Parameter, plan.Family),
                "Revit refused this association.",
                "The family parameter must have the data type of the element parameter (a length for an extrusion end, a material for a material)."));
            context.RecordModified(plan.Element);
        }

        IReadOnlyList<FamilyParameterInfo> parameters = plan.Family is null ? [] : [Describe(manager, plan.Family)];
        return Result(context, document, parameters, null, null, RevitElements.ToRef(plan.Element));
    }

    private EditFamilyResult NewFamily(WriteContext<EditFamilyRequest> context, Document document)
    {
        string template = TemplateFile(context);
        if (context.IsDryRun)
        {
            return new EditFamilyResult(FamilyEditOperations.NewFamily, null, _text.Create(System.IO.Path.GetFileNameWithoutExtension(template), DataClass.FilePath, Aliases.File), null, null, [], [], null, null, null);
        }

        Document created;
        try
        {
            created = document.Application.NewFamilyDocument(template);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not create a family from this template: " + RevitMessage.Of(ex),
                "Check that the file is a family template (.rft) for this Revit version.",
                ex);
        }

        context.Warn(
            "family_created",
            "The family is open in memory (not shown in Revit) and has no file yet. Edit it with its documentId, then save_document 'save_as' (.rfa) and load_family 'familyDocumentId'.");
        return new EditFamilyResult(
            FamilyEditOperations.NewFamily,
            DocumentResolver.GetId(created),
            _text.Create(created.Title, DataClass.FilePath, Aliases.File),
            created.OwnerFamily?.FamilyCategory?.BuiltInCategory.ToString(),
            null,
            [],
            TypeTexts(created.FamilyManager),
            CurrentType(created.FamilyManager),
            null,
            null);
    }

    private EditFamilyResult AddAlignment(WriteContext<EditFamilyRequest> context, Document document)
    {
        AlignmentPlan plan = PrepareAlignment(document, context.Request);
        if (context.IsDryRun)
        {
            return Result(context, document, [], null, null);
        }

        Dimension created = context.Transaction("BIMproxy: add family alignment", () => Refusal(
            () => document.FamilyCreate.NewAlignment(plan.View, plan.Plane.GetReference(), plan.Face),
            "Revit could not lock this face on the reference plane.",
            "The face must lie on the plane; add the alignment in a view where the plane shows as a line ('viewId')."));
        context.RecordCreated(created);
        return Result(context, document, [], null, null, RevitElements.ToRef(created));
    }

    private string TemplateFile(WriteContext<EditFamilyRequest> context)
    {
        EditFamilyRequest request = context.Request;
        if (string.IsNullOrWhiteSpace(request.TemplateFolder) || string.IsNullOrWhiteSpace(request.TemplatePath))
        {
            throw Missing(
                "'templateFolder' and 'templatePath' of a family template (.rft) are required.",
                "Ask the user to allow the folder of the family templates (Revit's Family Templates folder) in the BIMproxy settings.");
        }

        string full = FamilyFileSupport.Folders(Services).Resolve(request.TemplateFolder, request.TemplatePath, requireWrite: false, context.Egress);
        if (!full.EndsWith(".rft", StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(full))
        {
            throw Missing("The template path does not point to an existing family template (.rft) in this folder.", "Pass the relative path of a .rft file below the folder alias.");
        }

        if ((System.IO.File.GetAttributes(full) & System.IO.FileAttributes.ReparsePoint) != 0)
        {
            throw Missing("The template path is a link: BIMproxy does not follow links.", "Use the real file below the folder.");
        }

        return full;
    }

    private static AlignmentPlan PrepareAlignment(Document document, EditFamilyRequest request)
    {
        if (request.ElementId is not > 0 || document.GetElement(new ElementId(request.ElementId.Value)) is not GenericForm form)
        {
            throw Missing("'elementId' is not a form of the family.", "Pass the id of a form (edit_family 'list').");
        }

        if (request.ReferenceIds is not { Count: 1 } ids || document.GetElement(new ElementId(ids[0])) is not ReferencePlane plane)
        {
            throw Missing("'referenceIds' must hold the one reference plane to lock the face on.", "Pass the id of a reference plane (edit_family 'list').");
        }

        XYZ normal = plane.Normal;
        PlanarFace? best = null;
        double bestDistance = double.MaxValue;
        foreach (GeometryObject geometry in form.get_Geometry(new Options { ComputeReferences = true }) ?? Enumerable.Empty<GeometryObject>())
        {
            if (geometry is not Solid solid)
            {
                continue;
            }

            foreach (Face face in solid.Faces)
            {
                if (face is PlanarFace planar && planar.Reference is not null && Math.Abs(Math.Abs(planar.FaceNormal.DotProduct(normal)) - 1) < 1e-6)
                {
                    double distance = Math.Abs((planar.Origin - plane.BubbleEnd).DotProduct(normal));
                    if (distance < bestDistance)
                    {
                        best = planar;
                        bestDistance = distance;
                    }
                }
            }
        }

        if (best is null)
        {
            throw Missing("The form has no flat face parallel to the reference plane.", "Pick a reference plane parallel to a face of the form.");
        }

        if (bestDistance > document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No face of the form lies on the reference plane: an alignment only locks a face that is already on it.",
                "Draw the form or the reference plane so that they meet, then lock them.",
                ErrorDetails.Technical(("nearestFaceDistance", RevitUnits.ToRoundedMetres(bestDistance).ToString(CultureInfo.InvariantCulture))));
        }

        View view = request.ViewId is > 0
            ? document.GetElement(new ElementId(request.ViewId.Value)) as View
                ?? throw Missing("'viewId' is not a view of the family.", "Omit it to use the first view where the plane shows as a line.")
            : FirstView(document, v => (v is ViewPlan || v.ViewType == ViewType.Elevation) && Math.Abs(v.ViewDirection.DotProduct(normal)) < 1e-6)
                ?? throw Missing("No plan or elevation of the family shows this reference plane as a line.", "Pass 'viewId'.");
        return new AlignmentPlan(plane, best.Reference, view);
    }

    private static Family OpenableFamily(Document document, long? familyId)
    {
        if (familyId is not > 0 || document.GetElement(new ElementId(familyId.Value)) is not Family family)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'familyId' is not a family of this document.", "Call list_families for the family ids.");
        }

        if (family.IsInPlace || !family.IsEditable)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This family cannot be edited: it is an in-place or system-owned family.", "Choose a loadable family (list_families).");
        }

        return family;
    }

    private static NewParameter PrepareNewParameter(FamilyManager manager, EditFamilyRequest request)
    {
        string name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' of the new parameter is required.", "Pass a name such as 'Width'.");
        }

        if (FamilyEditSupport.TryFindParameter(manager, name) is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The family already has a parameter of this name.", "Choose another name, or use set_parameter.");
        }

        string dataType = request.DataType ?? "length";
        if (!ParameterVocabulary.DataTypes.Contains(dataType))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'dataType'.", "Use " + string.Join(", ", ParameterVocabulary.DataTypes) + ".");
        }

        bool dimensional = dataType is "length" or "area" or "volume" or "angle";
        string groupName = request.Group ?? (dimensional ? FamilyEditSupport.DimensionsGroup : "data");
        ForgeTypeId group;
        try
        {
            group = FamilyEditSupport.GroupId(groupName);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'group'.", "Use dimensions, identity_data, data, general, text, constraints, construction, graphics, materials or visibility.");
        }

        if (!manager.IsUserAssignableParameterGroup(group))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This group cannot hold family parameters.", "Use dimensions, data or identity_data.");
        }

        CheckValueAndFormula(request, typeRequired: manager.CurrentType is null);
        return new NewParameter(name, ParameterDefinitionSupport.DataTypeId(dataType), group, request.Instance == true);
    }

    private static FamilyParameter PrepareSetParameter(FamilyManager manager, EditFamilyRequest request)
    {
        FamilyParameter parameter = FamilyEditSupport.FindParameter(manager, request.Name);
        if (request.Value is null && request.Formula is null && string.IsNullOrWhiteSpace(request.NewName) && request.Instance is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "set_parameter needs 'value', 'formula', 'newName' or 'instance'.", "Pass what changes.");
        }

        CheckValueAndFormula(request, typeRequired: manager.CurrentType is null);
        if (request.Value is not null)
        {
            _ = ValueType(manager, request.TypeName);
            if (parameter.IsDeterminedByFormula && request.Formula is not { Length: 0 })
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A formula drives this parameter: its value cannot be set.", "Pass 'formula': \"\" to remove the formula with the value, or change the formula.");
            }

            if (parameter.IsReporting)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A reporting parameter takes its value from the geometry.", "Change the dimension it reports instead.");
            }
        }

        if (request.Formula is { Length: > 0 } && !parameter.CanAssignFormula)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This parameter cannot take a formula.", "Formulas apply to parameters that are not reporting nor built-in.");
        }

        if (!string.IsNullOrWhiteSpace(request.NewName)
            && FamilyEditSupport.TryFindParameter(manager, request.NewName!.Trim()) is { } other
            && !other.Id.Equals(parameter.Id))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Another parameter already has the new name.", "Choose another name.");
        }

        if (RevitElements.ToInt64(parameter.Id) < 0 && (request.Instance is not null || !string.IsNullOrWhiteSpace(request.NewName)))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A built-in parameter cannot be renamed or change between instance and type.", "Change only its value or formula.");
        }

        return parameter;
    }

    private static void CheckValueAndFormula(EditFamilyRequest request, bool typeRequired)
    {
        if (request.Value is not null && request.Formula is { Length: > 0 })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'value' or a 'formula', not both.", "A formula computes the value.");
        }

        if (request.Value is not null && typeRequired)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The family has no type to hold a value.", "Add a type first (add_type).");
        }
    }

    private static FamilyType ValueType(FamilyManager manager, string? typeName) =>
        string.IsNullOrWhiteSpace(typeName)
            ? manager.CurrentType ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The family has no type to hold a value.", "Add a type first (add_type).")
            : FamilyEditSupport.FindType(manager, typeName);

    private static FamilyParameter Removable(FamilyManager manager, string? name)
    {
        FamilyParameter parameter = FamilyEditSupport.FindParameter(manager, name);
        if (RevitElements.ToInt64(parameter.Id) < 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Built-in parameters cannot be removed.", "Remove only parameters added to the family.");
        }

        return parameter;
    }

    // Used: associated with element parameters, labelling a dimension, or named in a formula.
    private static bool IsUsed(FamilyManager manager, FamilyParameter parameter)
    {
        if (parameter.AssociatedParameters.Size > 0)
        {
            return true;
        }

        string name = parameter.Definition.Name;
        foreach (FamilyParameter other in manager.Parameters)
        {
            if (other.Formula is { Length: > 0 } formula && formula.Contains(name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NewTypeName(FamilyManager manager, string? typeName)
    {
        string name = (typeName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeName' of the new type is required.", "Pass a name such as '600 x 900'.");
        }

        if (FamilyEditSupport.TryFindType(manager, name) is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The family already has a type of this name.", "Choose another name.");
        }

        return name;
    }

    private static (FamilyType Type, string NewName) PrepareRenameType(FamilyManager manager, EditFamilyRequest request)
    {
        FamilyType type = FamilyEditSupport.FindType(manager, request.TypeName);
        string newName = NewTypeName(manager, request.NewName);
        return (type, newName);
    }

    private static FamilyType DeletableType(FamilyManager manager, string? typeName)
    {
        FamilyType type = FamilyEditSupport.FindType(manager, typeName);
        if (manager.Types.Size <= 1)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The last type of a family cannot be deleted.", "Add another type first, or rename this one.");
        }

        return type;
    }

    private static FormPlan PrepareForm(Document document, EditFamilyRequest request)
    {
        string plane = FamilyPlanes.Normalize(request.Plane);
        double offset = request.Offset ?? 0;
        double minSegment = RevitUnits.ToMetres(document.Application.ShortCurveTolerance);
        XYZ MapOnPlane(double u, double v) => FamilyEditSupport.ToXyz(FamilyPlanes.ToModel(plane, offset, u, v), isPoint: true);
        XYZ origin = MapOnPlane(0, 0);
        Plane sketch = Plane.CreateByOriginAndBasis(origin, FamilyEditSupport.ToXyz(FamilyPlanes.UAxis(plane), false), FamilyEditSupport.ToXyz(FamilyPlanes.VAxis(plane), false));
        switch (request.Form)
        {
            case "extrusion":
                {
                    double end = request.End ?? throw Missing("'end' (m) is required for an extrusion.", "Pass the end of the extrusion along the normal, for example 1.");
                    double start = request.Start ?? 0;
                    if (Math.Abs(end - start) < minSegment)
                    {
                        throw Missing("'start' and 'end' of the extrusion are the same.", "Give the extrusion a depth.");
                    }

                    CurveArrArray profile = FamilyEditSupport.Profile(request.Outline, request.Arcs, request.Holes, minSegment, MapOnPlane);
                    return new FormPlan(sketch, profile, RevitUnits.ToFeet(start), RevitUnits.ToFeet(end), null, null, null);
                }

            case "blend":
                {
                    double end = request.End ?? throw Missing("'end' (m) is required for a blend: the height of its top profile.", "Pass for example 1.");
                    if (Math.Abs(end) < minSegment || request.Holes is { Count: > 0 })
                    {
                        throw Missing("A blend needs a height ('end') and takes no holes.", "Pass 'end' and one base and one top profile.");
                    }

                    FamilyVector normal = FamilyPlanes.Normal(plane);
                    XYZ shift = FamilyEditSupport.ToXyz(new FamilyVector(normal.X * end, normal.Y * end, normal.Z * end), isPoint: true);
                    CurveArrArray profile = FamilyEditSupport.Profile(request.Outline, request.Arcs, null, minSegment, MapOnPlane);
                    OutlineSupport.Loop top = FamilyEditSupport.Loop(request.TopOutline, null, minSegment, (u, v) => MapOnPlane(u, v) + shift, "topOutline");
                    return new FormPlan(sketch, profile, 0, RevitUnits.ToFeet(end), FamilyEditSupport.ToArray(OutlineSupport.Oriented(top, counterclockwise: true)), null, null);
                }

            case "revolution":
                {
                    if (request.Axis is not { Count: 2 } axis || axis.Any(p => p is not { Count: 2 }))
                    {
                        throw Missing("'axis' (2 points [u, v]) is required for a revolution.", "Pass the axis in the plane of the profile, for example [[0, 0], [0, 1]].");
                    }

                    XYZ a = MapOnPlane(axis[0][0], axis[0][1]);
                    XYZ b = MapOnPlane(axis[1][0], axis[1][1]);
                    if (a.DistanceTo(b) < document.Application.ShortCurveTolerance)
                    {
                        throw Missing("The two points of 'axis' are the same.", "Pass two distinct points.");
                    }

                    CurveArrArray profile = FamilyEditSupport.Profile(request.Outline, request.Arcs, request.Holes, minSegment, MapOnPlane);
                    double startAngle = UnitUtils.ConvertToInternalUnits(request.Start ?? 0, UnitTypeId.Degrees);
                    double endAngle = UnitUtils.ConvertToInternalUnits(request.End ?? 360, UnitTypeId.Degrees);
                    return new FormPlan(sketch, profile, startAngle, endAngle, null, Line.CreateBound(a, b), null);
                }

            case "sweep":
                {
                    IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateChain(request.Path, null, minSegment, "path");
                    CurveArray path = FamilyEditSupport.ToArray(edges.Select(e => (Curve)Line.CreateBound(MapOnPlane(e.Start.X, e.Start.Y), MapOnPlane(e.End.X, e.End.Y))));
                    CurveArrArray profile = FamilyEditSupport.Profile(request.Outline, request.Arcs, request.Holes, minSegment, static (x, y) => new XYZ(RevitUnits.ToFeet(x), RevitUnits.ToFeet(y), 0));
                    return new FormPlan(sketch, profile, 0, 0, null, null, path);
                }

            default:
                throw Missing("'form' is required: extrusion, blend, revolution or sweep.", "Pass 'form'.");
        }
    }

    private static PlanePlan PreparePlane(Document document, EditFamilyRequest request)
    {
        string plane = FamilyPlanes.Normalize(request.Plane);
        double offset = request.Offset ?? 0;
        if (request.Path is not { Count: 2 } points || points.Any(p => p is not { Count: 2 }))
        {
            throw Missing("'path' (2 points [u, v]) is required for a reference plane.", "Pass two points of the plane in 'plane', for example [[0.3, -1], [0.3, 1]] in xy for a vertical plane at x = 0.3.");
        }

        XYZ bubble = FamilyEditSupport.ToXyz(FamilyPlanes.ToModel(plane, offset, points[0][0], points[0][1]), isPoint: true);
        XYZ free = FamilyEditSupport.ToXyz(FamilyPlanes.ToModel(plane, offset, points[1][0], points[1][1]), isPoint: true);
        if (bubble.DistanceTo(free) < document.Application.ShortCurveTolerance)
        {
            throw Missing("The two points of 'path' are the same.", "Pass two distinct points.");
        }

        View view = FirstView(document, v => v is ViewPlan)
            ?? FirstView(document, _ => true)
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The family has no view to draw a reference plane in.", "Use a family template with views.");
        return new PlanePlan(bubble, free, FamilyEditSupport.ToXyz(FamilyPlanes.Normal(plane), isPoint: false), view);
    }

    private static DimensionPlan PrepareDimension(Document document, EditFamilyRequest request)
    {
        if (request.ReferenceIds is not { Count: >= 2 } ids)
        {
            throw Missing("'referenceIds' (2 to 20 reference planes) is required.", "Pass the ids of parallel reference planes (edit_family 'list').");
        }

        var planes = new List<ReferencePlane>(ids.Count);
        foreach (long id in ids.Distinct())
        {
            planes.Add(document.GetElement(new ElementId(id)) as ReferencePlane
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "An id of 'referenceIds' is not a reference plane.", "Pass ids from edit_family 'list' (referencePlanes).", ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture)))));
        }

        XYZ normal = planes[0].Normal;
        if (planes.Count < 2 || planes.Any(p => Math.Abs(Math.Abs(p.Normal.DotProduct(normal)) - 1) > 1e-6))
        {
            throw Missing("The reference planes are not 2 distinct parallel planes.", "Dimension parallel reference planes only.");
        }

        XYZ start = Middle(planes[0]);
        double[] distances = planes.Select(p => (Middle(p) - start).DotProduct(normal)).ToArray();
        double low = distances.Min();
        double high = distances.Max();
        if (high - low < document.Application.ShortCurveTolerance)
        {
            throw Missing("The reference planes are at the same place.", "Dimension planes that are apart.");
        }

        View view;
        if (request.ViewId is > 0)
        {
            view = document.GetElement(new ElementId(request.ViewId.Value)) as View
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of the family.", "Omit it to use the first view where the planes show as lines.");
        }
        else
        {
            view = FirstView(document, v => (v is ViewPlan || v.ViewType == ViewType.Elevation) && Math.Abs(v.ViewDirection.DotProduct(normal)) < 1e-6)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "No plan or elevation of the family shows these reference planes as lines.", "Pass 'viewId'.");
        }

        // The dimension line runs along the normal, in the plane of the view.
        XYZ direction = view.ViewDirection;
        XYZ Flatten(XYZ point) => point - (direction.DotProduct(point - view.Origin) * direction);
        Line line = Line.CreateBound(Flatten(start + (normal * low)), Flatten(start + (normal * high)));

        FamilyParameter? label = null;
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            label = FamilyEditSupport.FindParameter(document.FamilyManager, request.Name);
            if (FamilyEditSupport.DataTypeName(label) != "length")
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A linear dimension is labelled by a length parameter.", "Add a length parameter (add_parameter) and label with it.");
            }
        }

        return new DimensionPlan(planes, view, line, label);
    }

    private Association PrepareAssociation(Document document, EditFamilyRequest request)
    {
        if (request.ElementId is not > 0 || document.GetElement(new ElementId(request.ElementId.Value)) is not { } element)
        {
            throw Missing("'elementId' is not an element of the family.", "Pass the id of a form (edit_family 'list').");
        }

        if (string.IsNullOrWhiteSpace(request.Parameter))
        {
            throw Missing("'parameter' of the element is required.", "Pass for example EXTRUSION_END_PARAM or MATERIAL_ID_PARAM.");
        }

        ParameterSlot slot = _resolver.ResolveRequested(element, elementType: null, [request.Parameter!])[0];
        FamilyManager manager = document.FamilyManager;
        if (!manager.CanElementParameterBeAssociated(slot.Parameter))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This element parameter cannot be driven by a family parameter.", "Use a parameter that shows the association button in Revit, such as the extrusion end or the material.");
        }

        FamilyParameter? family = string.IsNullOrWhiteSpace(request.Name) ? null : FamilyEditSupport.FindParameter(manager, request.Name);
        return new Association(element, slot.Parameter, slot.CanonicalId, family);
    }

    private static View? FirstView(Document document, Func<View, bool> accept)
    {
        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(View)).Cast<View>()
            .Where(v => !v.IsTemplate && accept(v))
            .OrderBy(v => v.ViewType == ViewType.FloorPlan ? 0 : v is ViewPlan ? 1 : 2)
            .ThenBy(v => RevitElements.ToInt64(v.Id))
            .FirstOrDefault();
    }

    private static XYZ Middle(ReferencePlane plane) => (plane.BubbleEnd + plane.FreeEnd) / 2;

    private static string FormKind(GenericForm form) => form switch
    {
        Extrusion => "extrusion",
        Blend => "blend",
        Revolution => "revolution",
        Sweep => "sweep",
        _ => "form",
    };

    private static void SetFormula(FamilyManager manager, FamilyParameter parameter, string formula) =>
        Refusal(
            () => manager.SetFormula(parameter, formula.Length == 0 ? null : formula),
            "Revit refused this formula.",
            "Parameter names in a formula are case-sensitive, units must agree (a length times a number), and formulas cannot refer to each other in a circle.");

    private static void ApplyFormulaAndValue(FamilyManager manager, FamilyParameter parameter, EditFamilyRequest request)
    {
        if (request.Formula is { Length: > 0 } formula)
        {
            SetFormula(manager, parameter, formula);
        }
        else if (request.Value is { } value)
        {
            FamilyEditSupport.InType(manager, ValueType(manager, request.TypeName), () => FamilyEditSupport.SetValue(manager, parameter, value));
        }
    }

    // Revit's argument refusals of the family editor become clear invalid_arguments errors.
    private static void Refusal(Action body, string message, string hint) => _ = Refusal(() =>
    {
        body();
        return true;
    }, message, hint);

    private static T Refusal<T>(Func<T> body, string message, string hint)
    {
        try
        {
            return body();
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, message.TrimEnd('.') + ": " + RevitMessage.Of(ex), hint, ex);
        }
    }

    private static BimproxyException Missing(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    private static void RecordStep(WriteContext<EditFamilyRequest> context, Element element, FamilyUndoStep step) =>
        context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(element.Id), element.UniqueId, UndoOperationKind.RestoreFamily, ParameterKey: step.Action, StringValue: step.Encode()));

    private ParameterData? Data(string? value, bool text) =>
        value is null ? null : ParameterData.FromText(_text.Create(value, text ? DataClass.FreeText : DataClass.Technical));

    private FamilyParameterInfo Describe(FamilyManager manager, FamilyParameter parameter)
    {
        string? value = manager.CurrentType is { } current ? FamilyEditSupport.DisplayValue(current, parameter) : null;
        string? formula = parameter.Formula;
        return new FamilyParameterInfo(
            _text.Create(parameter.Definition?.Name ?? string.Empty, DataClass.Technical),
            parameter.IsInstance,
            FamilyEditSupport.DataTypeName(parameter),
            FamilyEditSupport.GroupName(parameter.Definition?.GetGroupTypeId()),
            string.IsNullOrEmpty(formula) ? null : _text.Create(formula!, DataClass.Technical),
            value is null ? null : _text.Create(value, FamilyEditSupport.IsText(parameter) ? DataClass.FreeText : DataClass.Technical),
            parameter.IsShared,
            parameter.IsReporting,
            parameter.AssociatedParameters.Size);
    }

    private List<ModelText> TypeTexts(FamilyManager manager) =>
        FamilyEditSupport.TypeNames(manager).Take(EditFamilyTool.MaxListed).Select(n => _text.Create(n, DataClass.Technical)).ToList();

    private ModelText? CurrentType(FamilyManager manager) =>
        manager.CurrentType is { } current ? _text.Create(current.Name, DataClass.Technical) : null;

    private EditFamilyResult Result(
        WriteContext<EditFamilyRequest> context,
        Document document,
        IReadOnlyList<FamilyParameterInfo> parameters,
        IReadOnlyList<FamilyFormInfo>? forms,
        IReadOnlyList<FamilyPlaneInfo>? planes,
        ElementRef? element = null) =>
        new(
            context.Request.Operation,
            context.Document.Id,
            null,
            document.OwnerFamily?.FamilyCategory?.BuiltInCategory.ToString(),
            element,
            parameters,
            TypeTexts(document.FamilyManager),
            CurrentType(document.FamilyManager),
            forms,
            planes);

    private sealed record NewParameter(string Name, ForgeTypeId Spec, ForgeTypeId Group, bool Instance);

    private sealed record FormPlan(Plane Plane, CurveArrArray Profile, double Start, double End, CurveArray? Top, Line? Axis, CurveArray? Path);

    private sealed record PlanePlan(XYZ Bubble, XYZ Free, XYZ Cut, View View);

    private sealed record DimensionPlan(IReadOnlyList<ReferencePlane> Planes, View View, Line Line, FamilyParameter? Label);

    private sealed record AlignmentPlan(ReferencePlane Plane, Reference Face, View View);

    private sealed record Association(Element Element, Parameter Parameter, string Key, FamilyParameter? Family);
}
