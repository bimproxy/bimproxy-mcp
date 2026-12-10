// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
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

/// <summary>Handler for <c>manage_shared_parameters</c> (parameters, Write): list, create and bind the definitions of a shared parameter file.</summary>
public sealed class ManageSharedParametersHandler : RevitWriteHandler<ManageSharedParametersRequest, ManageSharedParametersResult>
{
    private const string List = "list";
    private const string Create = "create";
    private const string Bind = "bind";

    /// <summary>Number of definitions that a 'list' returns at most.</summary>
    private const int MaxListed = 500;

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;
    private bool _overwritesFile;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public ManageSharedParametersHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SharedAndGlobalParameterTools.ManageShared;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageSharedParametersRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageSharedParametersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageSharedParametersResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageSharedParametersResult;

    /// <inheritdoc />
    protected override RiskLevel DeclaredRiskHook(WriteContext<ManageSharedParametersRequest> context, WritePlan plan) =>
        RiskForFileOverwrite(_overwritesFile);

    /// <summary>
    /// Creating a definition changes a file, not the model: it needs no transaction group, so nothing can fail (cancellation, a dialog)
    /// after the file was written and leave a change the call reported as failed.
    /// </summary>
    /// <param name="context">Write context.</param>
    /// <returns>False for a real <c>create</c>.</returns>
    protected override bool UsesTransactionGroup(WriteContext<ManageSharedParametersRequest> context) =>
        context.IsDryRun || context.Request.Operation != Create;

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageSharedParametersRequest> context, WriteChangeSnapshot changes) =>
        !context.IsDryRun && context.Request.Operation == Create
            ? UndoAvailability.Unavailable("the shared parameter file on disk was changed: undo never changes files, edit or delete the file yourself")
            : base.BuildUndoHook(context, changes);

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageSharedParametersRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request, context.Egress);
        if (prepared.Operation == Create && context.IsInBatch)
        {
            // The file is written at once and a batch that fails later cannot take the definition back out of it.
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Creating a shared parameter definition cannot run inside execute_batch: it changes a file, which a failed batch cannot roll back.",
                "Call manage_shared_parameters with operation 'create' on its own, then use it in the batch.");
        }

        _overwritesFile = prepared.Operation == Create && prepared.NeedsConfirm;
        return new WritePlan(
            CreateCount: prepared.Operation is Create or Bind ? 1 : 0,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: prepared.Operation switch
            {
                List => "Read a shared parameter file.",
                Create => "Add a definition to a shared parameter file.",
                _ => "Bind a shared parameter definition to categories.",
            },
            AlwaysConfirm: prepared.NeedsConfirm);
    }

    /// <inheritdoc />
    protected override ManageSharedParametersResult Apply(WriteContext<ManageSharedParametersRequest> context)
    {
        Document document = context.Document.Document;
        ManageSharedParametersRequest request = context.Request;
        Prepared prepared = Prepare(document, request, context.Egress);

        if (prepared.Operation == Create)
        {
            if (context.IsDryRun)
            {
                return new ManageSharedParametersResult(Create, [], null, null, !prepared.FileExists);
            }

            string fileGroup = string.IsNullOrWhiteSpace(request.FileGroup) ? ParameterVocabulary.DefaultFileGroup : request.FileGroup!.Trim();
            // A file that this call creates is deleted again when the definition cannot be added (an existing file cannot be
            // restored: Revit has no way to remove a definition, which is why it asks for confirmation before changing one).
            bool succeeded = false;
            try
            {
                using ParameterDefinitionSupport.SharedFileScope scope = ParameterDefinitionSupport.OpenFile(document.Application, prepared.FullPath, create: true, out bool created);
                ExternalDefinition definition = ParameterDefinitionSupport.CreateDefinition(scope.File, fileGroup, prepared.Name!, prepared.DataType!, prepared.Guid);
                context.Warn("shared_file_changed", "The shared parameter file on disk was changed: undo never changes files.");
                SharedParameterFileGroup group = new(_text.Create(fileGroup, DataClass.Technical), [Describe(definition)]);
                var result = new ManageSharedParametersResult(Create, [group], definition.GUID.ToString("D"), null, created);
                succeeded = true;
                return result;
            }
            finally
            {
                if (!succeeded && !prepared.FileExists)
                {
                    DeleteFileCreatedByThisCall(prepared.FullPath);
                }
            }
        }

        using ParameterDefinitionSupport.SharedFileScope open = ParameterDefinitionSupport.OpenFile(document.Application, prepared.FullPath, create: false, out _);
        if (prepared.Operation == List)
        {
            return new ManageSharedParametersResult(List, ListGroups(context, open.File), null, null, false);
        }

        ExternalDefinition target = ParameterDefinitionSupport.FindDefinition(open.File, request.SharedGuid, request.Name, request.FileGroup)
            ?? throw NotInFile();
        List<Category> categories = ParameterDefinitionSupport.ResolveCategories(document, _categories, prepared.Categories!);
        SharedParameterElement bound = ParameterDefinitionSupport.InsertBinding(
            context,
            target,
            prepared.Instance,
            categories,
            ParameterDefinitionSupport.GroupId(prepared.Group!));
        return new ManageSharedParametersResult(Bind, [], target.GUID.ToString("D"), RevitElements.ToRef(bound), false);
    }

    private static void DeleteFileCreatedByThisCall(string fullPath)
    {
        try
        {
            System.IO.File.Delete(fullPath);
        }
        catch (System.IO.IOException)
        {
            // Left in place: the user can delete the empty file; the call itself already reports its own failure.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above: the original failure is what the caller must see.
        }
    }

    private static BimproxyException NotInFile() =>
        new(
            ErrorCodes.InvalidArguments,
            "The shared parameter file has no such definition.",
            "Call manage_shared_parameters with operation 'list' to see the definitions, or 'create' to add one.");

    private List<SharedParameterFileGroup> ListGroups(WriteContext<ManageSharedParametersRequest> context, DefinitionFile file)
    {
        var groups = new List<SharedParameterFileGroup>();
        int count = 0;
        foreach (DefinitionGroup group in file.Groups)
        {
            var definitions = new List<SharedParameterFileDefinition>();
            foreach (Definition definition in group.Definitions)
            {
                if (definition is not ExternalDefinition external)
                {
                    continue;
                }

                if (++count > MaxListed)
                {
                    context.Warn("truncated", "The file has more than 500 definitions: only the first 500 are listed.");
                    groups.Add(new SharedParameterFileGroup(_text.Create(group.Name, DataClass.Technical), definitions));
                    return groups;
                }

                definitions.Add(Describe(external));
            }

            groups.Add(new SharedParameterFileGroup(_text.Create(group.Name, DataClass.Technical), definitions));
        }

        return groups;
    }

    private SharedParameterFileDefinition Describe(ExternalDefinition definition) =>
        new(
            _text.Create(definition.Name, DataClass.Technical),
            definition.GUID.ToString("D"),
            ParameterDefinitionSupport.DataTypeName(definition.GetDataType()));

    private Prepared Prepare(Document document, ManageSharedParametersRequest request, EgressFilter egress)
    {
        string operation = request.Operation;
        if (operation is not (List or Create or Bind))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is not supported.", "Use list, create or bind.");
        }

        string relative = ParameterDefinitionRules.ValidateSharedFilePath(request.Path);
        AllowedFolders folders = new(Services.Settings.Current.EffectiveFiles);
        string full = folders.Resolve(request.Folder, relative, requireWrite: operation == Create, egress);
        bool exists = System.IO.File.Exists(full);

        if (operation == List)
        {
            return new Prepared(operation, full, exists, false, null, null, null, null, true, null);
        }

        if (operation == Create)
        {
            string name = ParameterDefinitionRules.ValidateName(request.Name);
            string dataType = ParameterDefinitionRules.ValidateDataType(request.DataType, ParameterVocabulary.DataTypes);
            if (!string.IsNullOrWhiteSpace(request.FileGroup))
            {
                _ = ParameterDefinitionRules.ValidateName(request.FileGroup);
            }

            Guid? guid = string.IsNullOrWhiteSpace(request.SharedGuid) ? null : ParameterDefinitionRules.ParseGuid(request.SharedGuid);
            if (exists)
            {
                using ParameterDefinitionSupport.SharedFileScope scope = ParameterDefinitionSupport.OpenFile(document.Application, full, create: false, out _);
                if (ParameterDefinitionSupport.FindDefinition(scope.File, null, name, null) is not null)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The shared parameter file already has a definition of this name.",
                        "Use 'bind' to bind it, or pick another name.");
                }
            }

            return new Prepared(operation, full, exists, exists, name, dataType, guid, null, true, null);
        }

        if (!exists)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The shared parameter file does not exist.", "Check the 'path', or call 'create' to make the file.");
        }

        if (string.IsNullOrWhiteSpace(request.SharedGuid) && string.IsNullOrWhiteSpace(request.Name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'bind' needs the definition: 'name' or 'guid'.", "Call manage_shared_parameters with operation 'list' to find it.");
        }

        IReadOnlyList<string> categories = ParameterDefinitionRules.ValidateCategories(request.Categories);
        _ = ParameterDefinitionSupport.ResolveCategories(document, _categories, categories);
        string group = ParameterDefinitionRules.ValidateGroup(request.Group);
        using (ParameterDefinitionSupport.SharedFileScope scope = ParameterDefinitionSupport.OpenFile(document.Application, full, create: false, out _))
        {
            ExternalDefinition definition = ParameterDefinitionSupport.FindDefinition(scope.File, request.SharedGuid, request.Name, request.FileGroup) ?? throw NotInFile();
            bool inProject = ParameterDefinitionSupport.ReadBindings(document).Any(b => b.SharedGuid == definition.GUID || string.Equals(b.Definition.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
            if (inProject)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The project already has a parameter with this name or GUID.",
                    "Use manage_project_parameters with 'bind' or 'rebind' to change its categories.");
            }
        }

        return new Prepared(operation, full, true, false, null, null, null, categories, request.Instance ?? true, group);
    }

    private sealed record Prepared(
        string Operation,
        string FullPath,
        bool FileExists,
        bool NeedsConfirm,
        string? Name,
        string? DataType,
        Guid? Guid,
        IReadOnlyList<string>? Categories,
        bool Instance,
        string? Group);
}
