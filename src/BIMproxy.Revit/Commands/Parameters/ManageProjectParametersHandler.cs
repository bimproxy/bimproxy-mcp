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
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Parameters;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Parameters;

/// <summary>Handler for <c>manage_project_parameters</c> (parameters, Write): create, bind, rebind and unbind project parameters.</summary>
public sealed class ManageProjectParametersHandler : RevitWriteHandler<ManageProjectParametersRequest, ManageProjectParametersResult>
{
    private const string Create = "create";
    private const string Bind = "bind";
    private const string Rebind = "rebind";
    private const string Unbind = "unbind";

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;
    private bool _valuesLost;
    private bool _overwritesFile;
    private bool _sharedFileWritten;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public ManageProjectParametersHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ParameterDefinitionTools.ManageProject;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageProjectParametersRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageProjectParametersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageProjectParametersResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageProjectParametersResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageProjectParametersRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request, context.Egress);
        _overwritesFile = prepared.Operation == Create && prepared.NeedsConfirm;
        return new WritePlan(
            CreateCount: prepared.Operation == Create ? 1 : 0,
            ModifyCount: prepared.Operation is Bind or Rebind ? 1 : 0,
            DeleteCount: prepared.Operation == Unbind ? 1 : 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: prepared.Operation switch
            {
                Create => "Create a shared project parameter and bind it to categories.",
                Bind => "Bind a project parameter to more categories.",
                Rebind => "Change the binding of a project parameter.",
                _ => "Remove a project parameter and its values.",
            },
            AlwaysConfirm: prepared.NeedsConfirm);
    }

    /// <inheritdoc />
    protected override ManageProjectParametersResult Apply(WriteContext<ManageProjectParametersRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request, context.Egress);
        _valuesLost = false;
        _sharedFileWritten = false;
        return prepared.Operation switch
        {
            Create => ApplyCreate(context, document, prepared),
            Unbind => ApplyUnbind(context, document, prepared),
            _ => ApplyRebind(context, document, prepared),
        };
    }

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => !_valuesLost;

    /// <inheritdoc />
    protected override RiskLevel DeclaredRiskHook(WriteContext<ManageProjectParametersRequest> context, WritePlan plan) =>
        RiskForFileOverwrite(_overwritesFile);

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageProjectParametersRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return base.BuildUndoHook(context, changes);
        }

        if (context.Request.Operation == Unbind)
        {
            return UndoAvailability.Unavailable("the removed parameter and its values are restored with Ctrl+Z in Revit");
        }

        if (_valuesLost)
        {
            return UndoAvailability.Unavailable("the values lost by dropping categories or switching between instance and type are restored with Ctrl+Z in Revit");
        }

        UndoAvailability undo = base.BuildUndoHook(context, changes);
        return _sharedFileWritten && undo.Available
            ? undo with { Reason = "undo removes the parameter from the project but never changes the shared parameter file on disk" }
            : undo;
    }

    private ManageProjectParametersResult ApplyCreate(WriteContext<ManageProjectParametersRequest> context, Document document, Prepared prepared)
    {
        string fileGroup = string.IsNullOrWhiteSpace(context.Request.FileGroup) ? ParameterVocabulary.DefaultFileGroup : context.Request.FileGroup!.Trim();
        List<Category> categories = ParameterDefinitionSupport.ResolveCategories(document, _categories, prepared.Categories!);
        bool instance = prepared.Instance ?? true;
        if (context.IsDryRun)
        {
            return Result(Create, null, prepared.Name!, null, instance, categories);
        }

        SharedParameterElement? created = null;
        bool wroteFile = false;
        bool fileCreated;
        BimproxyException? bindingFailure = null;
        using (ParameterDefinitionSupport.SharedFileScope scope = ParameterDefinitionSupport.OpenFile(document.Application, prepared.FullPath!, create: true, out fileCreated))
        {
            ExternalDefinition? found = ParameterDefinitionSupport.FindDefinition(scope.File, null, prepared.Name, null);
            ExternalDefinition definition = found ?? ParameterDefinitionSupport.CreateDefinition(scope.File, fileGroup, prepared.Name!, prepared.DataType!, null);
            wroteFile = found is null;
            try
            {
                created = ParameterDefinitionSupport.InsertBinding(
                    context,
                    definition,
                    instance,
                    categories,
                    ParameterDefinitionSupport.GroupId(prepared.Group!));
            }
            catch (BimproxyException ex) when (wroteFile)
            {
                bindingFailure = ex;
            }
        }

        if (bindingFailure is not null)
        {
            // The file change cannot be rolled back by Revit: remove the file only when this call made it, otherwise say what stays.
            if (fileCreated)
            {
                ParameterDefinitionSupport.DeleteQuietly(prepared.FullPath!);
            }

            throw new BimproxyException(
                bindingFailure.Code,
                bindingFailure.Message + (fileCreated
                    ? " The definition had been written to the new shared parameter file, which was removed again."
                    : " The definition had already been written to the shared parameter file and stays there: nothing in the project changed."),
                bindingFailure.Hint,
                bindingFailure);
        }

        if (wroteFile)
        {
            _sharedFileWritten = true;
            context.Warn("shared_file_changed", "The definition was added to the shared parameter file on disk: undo removes the parameter from the project but never changes that file.");
        }

        return Result(Create, created, prepared.Name!, created!.GuidValue, instance, categories);
    }

    private ManageProjectParametersResult ApplyRebind(WriteContext<ManageProjectParametersRequest> context, Document document, Prepared prepared)
    {
        ProjectBinding existing = prepared.Existing!;
        ParameterElement element = existing.Element!;
        List<Category> current = ParameterDefinitionSupport.CategoriesOf(existing.Binding);
        List<Category> target = prepared.Categories is null
            ? current
            : ParameterDefinitionSupport.ResolveCategories(document, _categories, prepared.Categories);
        if (prepared.Operation == Bind)
        {
            var seen = new HashSet<long>(current.Select(c => RevitElements.ToInt64(c.Id)));
            target = [.. current, .. target.Where(c => !seen.Contains(RevitElements.ToInt64(c.Id)))];
        }

        bool instance = prepared.Instance ?? existing.IsInstance;
        ForgeTypeId group = prepared.Group is null ? existing.Definition.GetGroupTypeId() : ParameterDefinitionSupport.GroupId(prepared.Group);

        _valuesLost = prepared.NeedsConfirm && !context.IsDryRun;
        context.RecordUndoOperation(ParameterDefinitionSupport.CaptureBinding(existing));
        context.Transaction(prepared.Operation == Bind ? "BIMproxy: bind project parameter" : "BIMproxy: rebind project parameter", () =>
        {
            ElementBinding binding = ParameterDefinitionSupport.MakeBinding(document, instance, target);

            // BindingMap.ReInsert(Definition, Binding, ForgeTypeId): since Revit 2022.
            if (!document.ParameterBindings.ReInsert(existing.Definition, binding, group))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to change the binding of this parameter.",
                    "Check that the categories accept this parameter and that the parameter is not used by a schedule or filter that needs its current categories.");
            }
        });

        context.RecordModified(element);
        ProjectBinding after = ParameterDefinitionSupport.ReadBindings(document).First(b => b.Definition.Id == existing.Definition.Id);
        return Result(prepared.Operation, element, existing.Definition.Name, existing.SharedGuid, after.IsInstance, ParameterDefinitionSupport.CategoriesOf(after.Binding));
    }

    private ManageProjectParametersResult ApplyUnbind(WriteContext<ManageProjectParametersRequest> context, Document document, Prepared prepared)
    {
        ProjectBinding existing = prepared.Existing!;
        string name = existing.Definition.Name;
        Guid? guid = existing.SharedGuid;
        bool instance = existing.IsInstance;
        ElementRef? reference = existing.Element is null ? null : RevitElements.ToRef(existing.Element);

        context.Transaction("BIMproxy: unbind project parameter", () =>
        {
            if (!document.ParameterBindings.Remove(existing.Definition))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to remove this parameter.",
                    "Check that the parameter is not used by a schedule, filter or tag that needs it.");
            }
        });

        return new ManageProjectParametersResult(Unbind, reference, _text.Create(name, DataClass.Technical), guid?.ToString("D"), instance ? "instance" : "type", []);
    }

    private ManageProjectParametersResult Result(string operation, Element? element, string name, Guid? guid, bool instance, IEnumerable<Category> categories) =>
        new(
            operation,
            element is null ? null : RevitElements.ToRef(element),
            _text.Create(name, DataClass.Technical),
            guid?.ToString("D"),
            instance ? "instance" : "type",
            categories.Select(c => CategoryCatalog.ToRef(c, _text)).ToList());

    private Prepared Prepare(Document document, ManageProjectParametersRequest request, EgressFilter egress)
    {
        string operation = request.Operation;
        if (operation is not (Create or Bind or Rebind or Unbind))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is not supported.", "Use create, bind, rebind or unbind.");
        }

        if (operation == Create)
        {
            return PrepareCreate(document, request, egress);
        }

        ProjectBinding existing = ParameterDefinitionSupport.FindBinding(document, request.ParameterId, request.SharedGuid, request.Name);
        if (existing.Element is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This project parameter has no parameter element and cannot be changed.",
                "Change it in Revit (Manage > Project Parameters).");
        }

        string? group = string.IsNullOrWhiteSpace(request.Group) ? null : ParameterDefinitionRules.ValidateGroup(request.Group);
        IReadOnlyList<string>? categories = request.Categories is null ? null : ParameterDefinitionRules.ValidateCategories(request.Categories);

        if (operation == Unbind)
        {
            return new Prepared(operation, null, null, null, null, null, existing, null, NeedsConfirm: true);
        }

        if (operation == Bind)
        {
            if (request.Instance is not null || group is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'bind' only adds categories.",
                    "Use 'rebind' to change the scope ('instance') or the 'group'.");
            }

            return new Prepared(operation, null, null, null, null, ParameterDefinitionRules.ValidateCategories(request.Categories), existing, null, NeedsConfirm: false);
        }

        if (categories is null && request.Instance is null && group is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'rebind' needs 'categories', 'instance' or 'group'.",
                "Pass what to change; categories are the complete new set.");
        }

        // Dropping a category or switching between instance and type loses the values stored on it.
        bool scopeChanges = request.Instance is { } wanted && wanted != existing.IsInstance;
        bool dropsCategories = false;
        if (categories is not null)
        {
            HashSet<long> kept = ParameterDefinitionSupport.ResolveCategories(document, _categories, categories).Select(c => RevitElements.ToInt64(c.Id)).ToHashSet();
            dropsCategories = ParameterDefinitionSupport.CategoriesOf(existing.Binding).Any(c => !kept.Contains(RevitElements.ToInt64(c.Id)));
        }

        return new Prepared(operation, null, null, group, request.Instance, categories, existing, null, NeedsConfirm: scopeChanges || dropsCategories);
    }

    private Prepared PrepareCreate(Document document, ManageProjectParametersRequest request, EgressFilter egress)
    {
        string name = ParameterDefinitionRules.ValidateName(request.Name);
        string dataType = ParameterDefinitionRules.ValidateDataType(request.DataType, ParameterVocabulary.DataTypes);
        string group = ParameterDefinitionRules.ValidateGroup(request.Group);
        IReadOnlyList<string> categories = ParameterDefinitionRules.ValidateCategories(request.Categories);
        _ = ParameterDefinitionSupport.ResolveCategories(document, _categories, categories);

        if (string.IsNullOrWhiteSpace(request.Folder) || string.IsNullOrWhiteSpace(request.Path))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'create' needs the shared parameter file: 'folder' and 'path'.",
                "Revit has no direct way to create a non-shared project parameter: BIMproxy makes a shared parameter, so pass an allowed folder alias and a '.txt' path such as 'Shared.txt' (created when missing).");
        }

        string relative = ParameterDefinitionRules.ValidateSharedFilePath(request.Path);
        if (ParameterDefinitionSupport.ReadBindings(document).Any(b => string.Equals(b.Definition.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A project parameter with this name already exists.",
                "Use 'bind' or 'rebind' to change it (list_parameter_definitions), or pick another name.");
        }

        AllowedFolders folders = new(Services.Settings.Current.EffectiveFiles);
        string full = folders.Resolve(request.Folder, relative, requireWrite: false, egress);
        bool needsWrite = true;
        bool fileExists = System.IO.File.Exists(full);
        if (fileExists)
        {
            using ParameterDefinitionSupport.SharedFileScope scope = ParameterDefinitionSupport.OpenFile(document.Application, full, create: false, out _);
            ExternalDefinition? existing = ParameterDefinitionSupport.FindDefinition(scope.File, null, name, null);
            if (existing is not null)
            {
                string actual = ParameterDefinitionSupport.DataTypeName(existing.GetDataType());
                if (!string.Equals(actual, dataType, StringComparison.Ordinal))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        string.Format(CultureInfo.InvariantCulture, "The shared parameter file already has a definition of this name with another data type ('{0}').", actual),
                        "Use that data type, or another name.");
                }

                needsWrite = false;
            }
        }

        if (needsWrite)
        {
            _ = folders.Resolve(request.Folder, relative, requireWrite: true, egress);
        }

        return new Prepared(Create, name, dataType, group, request.Instance, categories, null, full, NeedsConfirm: needsWrite && fileExists);
    }

    private sealed record Prepared(
        string Operation,
        string? Name,
        string? DataType,
        string? Group,
        bool? Instance,
        IReadOnlyList<string>? Categories,
        ProjectBinding? Existing,
        string? FullPath,
        bool NeedsConfirm);
}
