// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using ModelText = BIMproxy.Contracts.Model.ModelText;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Rules;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Rules;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>
/// <c>manage_types</c> (families, Write): duplicates, renames, replaces and deletes types. Duplicated types are deleted on
/// undo, renamed types get their name back, replaced instances get their previous type back (SetTypeId); deletions have no
/// automatic undo (Ctrl+Z in Revit).
/// </summary>
public sealed class ManageTypesHandler : RevitWriteHandler<ManageTypesRequest, ManageTypesResult>
{
    private const int MaxReportedIds = 50;

    private readonly ModelTextFactory _text;
    private readonly ProjectRulesProvider _rules;
    private bool _idsChanged;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="rules">Project rules provider (the practice charter of the model, if any).</param>
    public ManageTypesHandler(ToolHandlerServices services, ModelTextFactory text, ProjectRulesProvider rules)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => FamilyTools.ManageTypes;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageTypesRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageTypesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageTypesResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageTypesResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageTypesRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        switch (prepared.Operation)
        {
            case "duplicate":
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Duplicate one type.", OffCharterTypeName: OffCharterName(context.Document.Document, prepared));
            case "rename":
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Rename one type.", OffCharterTypeName: OffCharterName(context.Document.Document, prepared));
            case "replace":
                return new WritePlan(0, prepared.Instances.Count, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Replace the type of {0} instance(s).", prepared.Instances.Count));
            default:
                return new WritePlan(
                    0,
                    0,
                    prepared.DeleteCount,
                    DeletedElementKinds.None,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Delete {0} type(s) and {1} other element(s) that depend on them (instances and what is hosted on them).",
                        prepared.Types.Count,
                        Math.Max(0, prepared.DeleteCount - prepared.Types.Count)),
                    AlwaysConfirm: prepared.DeleteCount > prepared.Types.Count);
        }
    }

    /// <inheritdoc />
    protected override ManageTypesResult Apply(WriteContext<ManageTypesRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        var types = new List<ElementRef>();
        ModelText? name = null;
        int changed = 0;
        int deletedInstances = 0;
        _idsChanged = false;

        try
        {
            switch (prepared.Operation)
            {
                case "duplicate":
                    context.Transaction("BIMproxy: duplicate type", () =>
                    {
                        // ElementType.Duplicate(string): since Revit 2011.
                        ElementType created = prepared.Types[0].Duplicate(prepared.NewName!);
                        context.RecordCreated(created);
                        types.Add(RevitElements.ToRef(created));
                        name = _text.Create(created.Name, DataClass.Technical);
                    });
                    break;
                case "rename":
                    context.Transaction("BIMproxy: rename type", () =>
                    {
                        ElementType type = prepared.Types[0];
                        string before = type.Name;
                        if (!string.Equals(before, prepared.NewName, StringComparison.Ordinal))
                        {
                            context.RecordUndoElementName(type);
                            type.Name = prepared.NewName!;
                            context.RecordModified(type);
                            context.RecordChange(
                                type.Id,
                                "name",
                                ParameterData.FromText(_text.Create(before, DataClass.FreeText)),
                                ParameterData.FromText(_text.Create(type.Name, DataClass.FreeText)));
                        }

                        types.Add(RevitElements.ToRef(type));
                        name = _text.Create(type.Name, DataClass.Technical);
                    });
                    break;
                case "replace":
                    context.Transaction("BIMproxy: replace type", () =>
                    {
                        ElementType from = prepared.Types[0];
                        ElementRef before = RevitElements.ToRef(from);
                        ElementRef after = RevitElements.ToRef(prepared.ToType!);
                        List<ElementId> instanceIds = prepared.Instances.Select(e => e.Id).ToList();
                        foreach (Element instance in prepared.Instances)
                        {
                            context.RecordUndoTypeId(instance);
                        }

                        // Element.ChangeTypeId(Document, ICollection<ElementId>, ElementId): since Revit 2011.
                        IDictionary<ElementId, ElementId> replaced = Element.ChangeTypeId(document, instanceIds, prepared.ToType!.Id);
                        foreach (ElementId id in instanceIds)
                        {
                            if (replaced.TryGetValue(id, out ElementId? newId) && document.GetElement(newId) is { } created)
                            {
                                context.RecordCreated(created);
                            }
                            else if (document.GetElement(id) is { } instance)
                            {
                                context.RecordModified(instance);
                                context.RecordChange(id, "type", ParameterData.FromElement(before), ParameterData.FromElement(after));
                            }
                        }

                        if (replaced.Count > 0)
                        {
                            _idsChanged = true;
                            context.Warn(
                                "elements_replaced",
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Revit replaced {0} element(s) by new ones when changing the type: their ids changed (old id -> new id: {1}). Undo is not available: use Ctrl+Z in Revit.",
                                    replaced.Count,
                                    string.Join(", ", replaced.Take(MaxReportedIds).Select(p => RevitElements.ToInt64(p.Key).ToString(CultureInfo.InvariantCulture) + " -> " + RevitElements.ToInt64(p.Value).ToString(CultureInfo.InvariantCulture))) + (replaced.Count > MaxReportedIds ? ", ..." : string.Empty)));
                        }

                        changed = prepared.Instances.Count;
                        types.Add(after);
                    });
                    break;
                default:
                    context.Transaction("BIMproxy: delete types", () =>
                    {
                        List<ElementId> ids = prepared.Types.Select(t => t.Id).ToList();
                        types.AddRange(prepared.Types.Select(RevitElements.ToRef));
                        ICollection<ElementId> deleted = document.Delete(ids);
                        deletedInstances = Math.Max(0, deleted.Count - ids.Count);
                    });
                    break;
            }
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(prepared.Operation, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Refused(prepared.Operation, ex);
        }

        return new ManageTypesResult(prepared.Operation, types, name, changed, deletedInstances);
    }

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => !_idsChanged;

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageTypesRequest> context, WriteChangeSnapshot changes)
    {
        if (!context.IsDryRun && context.Request.Operation == "delete")
        {
            return UndoAvailability.Unavailable(DeleteElementsHandler.DeletionsUndoReason);
        }

        return !context.IsDryRun && _idsChanged
            ? UndoAvailability.Unavailable("Revit replaced elements by new ones with new ids: restore the old type with Ctrl+Z in Revit")
            : base.BuildUndoHook(context, changes);
    }

    // ADR 0034: a type created or renamed to a name the charter does not list asks for confirmation. No charter, nothing asked.
    private string? OffCharterName(Document document, Prepared prepared)
    {
        PracticeCharter? charter = PracticeCharter.From(_rules.Get(document)?.Rules);
        ElementType type = prepared.Types[0];
        if (charter is null || prepared.NewName is null || type.Category is not { } category)
        {
            return null;
        }

        // Category.BuiltInCategory: since Revit 2023.
        return charter.IsTypeAllowed(category.BuiltInCategory.ToString(), category.Name, prepared.NewName) ? null : prepared.NewName;
    }

    private static BimproxyException Refused(string operation, Exception ex) =>
        new(
            ErrorCodes.InvalidArguments,
            "Revit refused to " + operation + " the type.",
            "The name may already be used in the family, or the type cannot be changed or deleted (a default type, or the last type of a family).",
            ex);

    private static Prepared Prepare(Document document, ManageTypesRequest request)
    {
        string operation = request.Operation;
        switch (operation)
        {
            case "duplicate":
            case "rename":
                {
                    ElementType type = RequireType(document, request.TypeId, "typeId");
                    string newName = ValidateName(request.NewName);
                    if (operation == "duplicate" || !string.Equals(type.Name, newName, StringComparison.Ordinal))
                    {
                        using var elementCollector1 = new FilteredElementCollector(document);
                        bool taken = elementCollector1
                            .WhereElementIsElementType()
                            .OfType<ElementType>()
                            .Any(t => t.Id != type.Id
                                && t.Category?.Id == type.Category?.Id
                                && string.Equals(t.FamilyName, type.FamilyName, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(t.Name, newName, StringComparison.OrdinalIgnoreCase));
                        if (taken || (operation == "duplicate" && string.Equals(type.Name, newName, StringComparison.OrdinalIgnoreCase)))
                        {
                            throw new BimproxyException(
                                ErrorCodes.InvalidArguments,
                                "A type of this family already has this name.",
                                "Choose a name that no other type of the family uses.");
                        }
                    }

                    return new Prepared(operation, [type], newName, null, []);
                }

            case "replace":
                {
                    ElementType from = RequireType(document, request.TypeId, "typeId");
                    ElementType to = RequireType(document, request.ToTypeId, "toTypeId");
                    if (from.Id == to.Id)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' and 'toTypeId' are the same type.", "Pass two different types.");
                    }

                    if (request.ViewId is not null && request.Ids is { Count: > 0 })
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'viewId' or 'ids', not both.", "Restrict the replacement to a view, or to a list of instances.");
                    }

                    List<Element> instances = InstancesOf(document, from.Id, request.ViewId);
                    if (request.Ids is { Count: > 0 } ids)
                    {
                        if (ids.Count > FamilyTools.MaxElements)
                        {
                            throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 500 'ids' per call.", "Split the replacement into several calls.");
                        }

                        var wanted = new HashSet<long>(ids);
                        instances = instances.Where(e => wanted.Contains(RevitElements.ToInt64(e.Id))).ToList();
                    }

                    if (instances.Count > 0
                        && !Element.IsValidType(document, instances.Select(e => e.Id).ToList(), to.Id))
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "The new type does not suit every instance of the old type.",
                            "Choose a type of the same category and kind; check with list_types.");
                    }

                    return new Prepared(operation, [from], null, to, instances);
                }

            case "delete":
                {
                    if (request.TypeIds is not { Count: > 0 } typeIds || typeIds.Count > FamilyTools.MaxTypeIds)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeIds' must hold 1 to 100 type ids.", "List the types to delete, from list_types.");
                    }

                    List<ElementType> types = typeIds.Distinct().Select(id => RequireType(document, id, "typeIds")).ToList();
                    HashSet<ElementId> typeSet = types.Select(t => t.Id).ToHashSet();
                    foreach (ElementType type in types)
                    {
                        using var elementCollector2 = new FilteredElementCollector(document);
                        int remaining = elementCollector2
                            .WhereElementIsElementType()
                            .OfType<ElementType>()
                            .Count(t => !typeSet.Contains(t.Id)
                                && t.Category?.Id == type.Category?.Id
                                && string.Equals(t.FamilyName, type.FamilyName, StringComparison.OrdinalIgnoreCase));
                        if (remaining == 0)
                        {
                            throw new BimproxyException(
                                ErrorCodes.InvalidArguments,
                                "The last type of a family cannot be deleted.",
                                "Keep at least one type per family, or delete the family with delete_elements.");
                        }
                    }

                    using var elementCollector3 = new FilteredElementCollector(document);
                    List<Element> instances = elementCollector3
                        .WhereElementIsNotElementType()
                        .Where(e => typeSet.Contains(e.GetTypeId()))
                        .ToList();

                    // The real impact: the types, their instances and everything Revit deletes with them (hosted elements, tags...).
                    // Element.GetDependentElements(null): since Revit 2018.1.
                    var impacted = new HashSet<ElementId>(typeSet);
                    foreach (Element root in types.Cast<Element>().Concat(instances))
                    {
                        _ = impacted.Add(root.Id);
                        foreach (ElementId dependent in root.GetDependentElements(null))
                        {
                            if (dependent is not null && dependent != ElementId.InvalidElementId)
                            {
                                _ = impacted.Add(dependent);
                            }
                        }
                    }

                    return new Prepared(operation, types, null, null, instances, impacted.Count);
                }

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use duplicate, rename, replace or delete.");
        }
    }

    private static List<Element> InstancesOf(Document document, ElementId typeId, long? viewId)
    {
        ElementId? scope = null;
        if (viewId is { } id)
        {
            if (document.GetElement(new ElementId(id)) is not View view || view.IsTemplate)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Pass a view id from list_views.");
            }

            scope = view.Id;
        }

        using FilteredElementCollector collector = scope is { } scopeId ? new FilteredElementCollector(document, scopeId) : new FilteredElementCollector(document);
        return collector.WhereElementIsNotElementType().Where(e => e.GetTypeId() == typeId).ToList();
    }

    private static ElementType RequireType(Document document, long? id, string argument)
    {
        if (id is not { } value || value <= 0 || document.GetElement(new ElementId(value)) is not ElementType type)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' must be the id of a type of this document.",
                "Use an id returned by list_types.");
        }

        return type;
    }

    private static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !NamingUtils.IsValidName(name))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'newName' is missing, empty or contains characters prohibited by Revit.",
                "Give a name without the characters \\ : { } [ ] | ; < > ? ` ~.");
        }

        return name!.Trim();
    }

    private sealed record Prepared(string Operation, IReadOnlyList<ElementType> Types, string? NewName, ElementType? ToType, IReadOnlyList<Element> Instances, int DeleteCount = 0);
}
