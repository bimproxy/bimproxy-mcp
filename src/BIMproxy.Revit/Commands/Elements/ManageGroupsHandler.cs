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
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>Handler for <c>manage_groups</c> (toolset elements, Write): model groups and assemblies.</summary>
public sealed class ManageGroupsHandler : RevitWriteHandler<ManageGroupsRequest, ManageGroupsResult>
{
    private const string GroupKey = "group";
    private const string AssemblyKey = "assembly";

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    public ManageGroupsHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManageGroupsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageGroupsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageGroupsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageGroupsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageGroupsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageGroupsRequest> context)
    {
        ManageGroupsRequest request = context.Request;
        Document document = context.Document.Document;
        bool assembly = IsAssembly(request);
        switch (request.Operation)
        {
            case GroupOperations.List:
            case GroupOperations.Members:
                if (request.Operation == GroupOperations.Members)
                {
                    _ = FindContainer(document, request, assembly);
                }

                return new WritePlan(0, 0, 0, DeletedElementKinds.None, "Read groups or assemblies.");

            case GroupOperations.Create:
                {
                    List<ElementId> ids = ValidateMembers(document, request, assembly);
                    if (assembly)
                    {
                        _ = ResolveNamingCategory(document, request, ids);
                    }
                    else
                    {
                        EnsureNewGroupTypeName(document, request);
                    }

                    return new WritePlan(1, 0, 0, DeletedElementKinds.None, assembly ? "Create an assembly." : "Create a group.");
                }

            case GroupOperations.Ungroup:
                {
                    if (assembly)
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "Only groups can be ungrouped by this tool.",
                            "Disassemble the assembly in Revit.");
                    }

                    Element container = FindContainer(document, request, assembly: false);
                    return new WritePlan(0, MemberIds(container).Count, 0, DeletedElementKinds.None, "Ungroup a group.");
                }

            case GroupOperations.Place:
                _ = PlacementOf(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Place a group.");

            case GroupOperations.AssemblyViews:
                return new WritePlan(AssemblyViewsOf(document, request).Count, 0, 0, DeletedElementKinds.None, "Make the views of an assembly.");

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'list', 'members', 'create', 'ungroup', 'place' or 'assembly_views'.");
        }
    }

    /// <inheritdoc />
    protected override ManageGroupsResult Apply(WriteContext<ManageGroupsRequest> context)
    {
        ManageGroupsRequest request = context.Request;
        Document document = context.Document.Document;
        bool assembly = IsAssembly(request);
        string target = assembly ? GroupTargets.Assembly : GroupTargets.Group;
        switch (request.Operation)
        {
            case GroupOperations.List:
                return List(document, request.Operation, target, assembly);

            case GroupOperations.Members:
                {
                    Element container = FindContainer(document, request, assembly);
                    (List<ElementRef> members, bool truncated) = Members(container);
                    return new ManageGroupsResult(request.Operation, target, [Describe(container)], [], members, truncated);
                }

            case GroupOperations.Create:
                return assembly ? CreateAssembly(context) : CreateGroup(context);

            case GroupOperations.Ungroup:
                {
                    Element container = FindContainer(document, request, assembly: false);
                    GroupInfo info = Describe(container);
                    (List<ElementRef> members, bool truncated) = Members(container);
                    if (!context.IsDryRun)
                    {
                        // The group type stays (unused).
                        _ = context.Transaction("BIMproxy: ungroup", () => ((Group)container).UngroupMembers());
                        context.Warn("group_type_kept", "The group type remains in the model, unused; purge_unused removes it.");
                    }

                    return new ManageGroupsResult(request.Operation, target, [info], [], members, truncated);
                }

            case GroupOperations.Place:
                return Place(context);

            case GroupOperations.AssemblyViews:
                return MakeAssemblyViews(context);

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'list', 'members', 'create', 'ungroup', 'place' or 'assembly_views'.");
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageGroupsRequest> context, WriteChangeSnapshot changes)
    {
        if (!context.IsDryRun && string.Equals(context.Request.Operation, GroupOperations.Ungroup, StringComparison.Ordinal))
        {
            return UndoAvailability.Unavailable("ungroup_not_restorable");
        }

        return base.BuildUndoHook(context, changes);
    }

    /// <summary>Undoes the creation of a group or an assembly: dissolves it, its members stay.</summary>
    internal static void Undo(Element element, UndoOperation operation)
    {
        if (string.Equals(operation.ParameterKey, GroupKey, StringComparison.Ordinal) && element is Group group)
        {
            _ = group.UngroupMembers();
        }
        else if (string.Equals(operation.ParameterKey, AssemblyKey, StringComparison.Ordinal) && element is AssemblyInstance assembly)
        {
            _ = assembly.Disassemble();
        }
    }

    private static bool IsAssembly(ManageGroupsRequest request) =>
        string.Equals(request.Target, GroupTargets.Assembly, StringComparison.Ordinal);

    private static ICollection<ElementId> MemberIds(Element container) => container switch
    {
        Group group => group.GetMemberIds(),
        AssemblyInstance assembly => assembly.GetMemberIds(),
        _ => [],
    };

    private static (List<ElementRef> Members, bool Truncated) Members(Element container)
    {
        Document document = container.Document;
        ICollection<ElementId> ids = MemberIds(container);
        var members = new List<ElementRef>();
        foreach (ElementId id in ids)
        {
            if (members.Count >= ManageGroupsTool.MaxItems)
            {
                return (members, true);
            }

            if (document.GetElement(id) is { } member)
            {
                members.Add(RevitElements.ToRef(member));
            }
        }

        return (members, false);
    }

    private static Element FindContainer(Document document, ManageGroupsRequest request, bool assembly)
    {
        if (request.Id is not { } id || id <= 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'id' is required for this operation.", "Pass the id of a group or assembly from 'list'.");
        }

        Element? element = document.GetElement(new ElementId(id));
        bool ok = assembly ? element is AssemblyInstance : element is Group;
        if (!ok || element is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                assembly ? "The id is not an assembly of this document." : "The id is not a group of this document.",
                "Use 'list' to find the ids.");
        }

        return element;
    }

    private static List<ElementId> ValidateMembers(Document document, ManageGroupsRequest request, bool assembly)
    {
        IReadOnlyList<long>? ids = request.Ids;
        if (ids is null || ids.Count == 0 || ids.Count > ManageGroupsTool.MaxItems)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' must hold 1 to " + ManageGroupsTool.MaxItems.ToString(CultureInfo.InvariantCulture) + " element ids.",
                "Pass the ids of the elements to " + (assembly ? "assemble." : "group."));
        }

        var result = new List<ElementId>(ids.Count);
        var seen = new HashSet<long>();
        foreach (long id in ids)
        {
            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            if (element is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id does not correspond to an element of this document.",
                    "Check the ids with query_elements.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            if (element.GroupId != ElementId.InvalidElementId || element.AssemblyInstanceId != ElementId.InvalidElementId)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An element is already in a group or an assembly.",
                    "Ungroup it first, or leave it out.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            if (seen.Add(id))
            {
                result.Add(new ElementId(id));
            }
        }

        return result;
    }

    private static void EnsureNewGroupTypeName(Document document, ManageGroupsRequest request)
    {
        string? name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        if (!NamingUtils.IsValidName(name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The name contains characters that Revit names cannot have.", "Remove the characters { } [ ] | ; < > ? ` ~ from the name.");
        }

        using var elementCollector1 = new FilteredElementCollector(document);
        if (elementCollector1.OfClass(typeof(GroupType)).Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A group type of that name already exists.", "Choose another name.");
        }
    }

    private ElementId ResolveNamingCategory(Document document, ManageGroupsRequest request, List<ElementId> ids)
    {
        ElementId categoryId;
        if (!string.IsNullOrWhiteSpace(request.NamingCategory))
        {
            categoryId = new ElementId(_categories.ResolveOrThrow(request.NamingCategory!));
        }
        else
        {
            ElementId? best = ids
                .Select(id => document.GetElement(id)?.Category?.Id)
                .Where(id => id is not null)
                .GroupBy(id => RevitElements.ToInt64(id!))
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .Select(g => g.First())
                .FirstOrDefault();
            categoryId = best ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The elements have no category to name the assembly.", "Pass 'namingCategory'.");
        }

        if (!AssemblyInstance.IsValidNamingCategory(document, categoryId, ids))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The naming category must be the category of at least one member.",
                "Pass a 'namingCategory' that matches a member, such as 'OST_Walls'.");
        }

        if (!AssemblyInstance.AreElementsValidForAssembly(document, ids, categoryId))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Some elements cannot be part of an assembly (unsupported category, or already in another assembly).",
                "Leave them out; assemblies hold model elements only.");
        }

        return categoryId;
    }

    private ManageGroupsResult List(Document document, string operation, string target, bool assembly)
    {
        var containers = new List<GroupInfo>();
        var types = new List<GroupTypeInfo>();
        bool truncated = false;
        if (assembly)
        {
            using var elementCollector2 = new FilteredElementCollector(document);
            foreach (AssemblyInstance instance in elementCollector2.OfClass(typeof(AssemblyInstance)).Cast<AssemblyInstance>().OrderBy(a => RevitElements.ToInt64(a.Id)))
            {
                if (containers.Count >= ManageGroupsTool.MaxItems)
                {
                    truncated = true;
                    break;
                }

                containers.Add(Describe(instance));
            }
        }
        else
        {
            var instanceCounts = new Dictionary<long, int>();
            using var elementCollector3 = new FilteredElementCollector(document);
            foreach (Group group in elementCollector3.OfClass(typeof(Group)).Cast<Group>().OrderBy(g => RevitElements.ToInt64(g.Id)))
            {
                long typeKey = RevitElements.ToInt64(group.GetTypeId());
                instanceCounts[typeKey] = instanceCounts.TryGetValue(typeKey, out int n) ? n + 1 : 1;
                if (containers.Count >= ManageGroupsTool.MaxItems)
                {
                    truncated = true;
                    continue;
                }

                containers.Add(Describe(group));
            }

            using var elementCollector4 = new FilteredElementCollector(document);
            foreach (GroupType type in elementCollector4.OfClass(typeof(GroupType)).Cast<GroupType>().OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (types.Count >= ManageGroupsTool.MaxItems)
                {
                    truncated = true;
                    break;
                }

                types.Add(new GroupTypeInfo(
                    RevitElements.ToRef(type),
                    _text.Create(type.Name, DataClass.Technical),
                    instanceCounts.TryGetValue(RevitElements.ToInt64(type.Id), out int count) ? count : 0));
            }
        }

        return new ManageGroupsResult(operation, target, containers, types, [], truncated);
    }

    private ManageGroupsResult CreateGroup(WriteContext<ManageGroupsRequest> context)
    {
        ManageGroupsRequest request = context.Request;
        Document document = context.Document.Document;
        List<ElementId> ids = ValidateMembers(document, request, assembly: false);
        EnsureNewGroupTypeName(document, request);
        List<ElementRef> members = ids.Select(id => new ElementRef(RevitElements.ToInt64(id), document.GetElement(id).UniqueId)).ToList();
        if (context.IsDryRun)
        {
            return new ManageGroupsResult(request.Operation, GroupTargets.Group, [], [], members, false);
        }

        string? name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name!.Trim();
        Group group;
        try
        {
            // Revit creates a new group type for it.
            group = context.Transaction("BIMproxy: create group", () =>
            {
                Group created = document.Create.NewGroup(ids);
                if (name is not null)
                {
                    created.GroupType.Name = name;
                }

                return created;
            });
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to create the group. " + RevitMessage.Of(ex),
                "Check that the elements can be grouped together (same kind of elements, none in a group already).",
                IdDetails("elementIds", ids));
        }

        context.RecordCreated(group);
        context.RecordCreated(group.GroupType);
        context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(group.Id), group.UniqueId, UndoOperationKind.DissolveContainer, ParameterKey: GroupKey));
        return new ManageGroupsResult(request.Operation, GroupTargets.Group, [Describe(group)], [], members, false);
    }

    private ManageGroupsResult CreateAssembly(WriteContext<ManageGroupsRequest> context)
    {
        ManageGroupsRequest request = context.Request;
        Document document = context.Document.Document;
        List<ElementId> ids = ValidateMembers(document, request, assembly: true);
        ElementId categoryId = ResolveNamingCategory(document, request, ids);
        List<ElementRef> members = ids.Select(id => new ElementRef(RevitElements.ToInt64(id), document.GetElement(id).UniqueId)).ToList();
        if (context.IsDryRun)
        {
            return new ManageGroupsResult(request.Operation, GroupTargets.Assembly, [], [], members, false);
        }

        string? name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name!.Trim();
        AssemblyInstance assembly;
        try
        {
            // Its type exists only once the transaction is committed.
            assembly = context.Transaction("BIMproxy: create assembly", () => AssemblyInstance.Create(document, ids, categoryId));
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to create the assembly. " + RevitMessage.Of(ex),
                "Check that the elements can be assembled together and the naming category matches a member.",
                IdDetails("elementIds", ids));
        }

        context.RecordCreated(assembly);
        if (document.GetElement(assembly.GetTypeId()) is { } assemblyType)
        {
            context.RecordCreated(assemblyType);
        }

        context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(assembly.Id), assembly.UniqueId, UndoOperationKind.DissolveContainer, ParameterKey: AssemblyKey));
        if (name is not null)
        {
            try
            {
                context.Transaction("BIMproxy: name assembly", () =>
                {
                    assembly.AssemblyTypeName = name;
                });
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the assembly name. " + RevitMessage.Of(ex),
                    "Choose a unique name without special characters.",
                    IdDetails("assemblyId", [assembly.Id]));
            }
        }

        return new ManageGroupsResult(request.Operation, GroupTargets.Assembly, [Describe(assembly)], [], members, false);
    }

    private static (GroupType Type, XYZ Point) PlacementOf(Document document, ManageGroupsRequest request)
    {
        GroupType type = (request.TypeId is { } id && id > 0 ? document.GetElement(new ElementId(id)) : null) as GroupType
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a group type of this document.", "Call 'list' and pass the id of one of its types.");
        if (request.Point is not { Count: 2 or 3 } point || point.Any(v => !CoordinateFrameTransform.IsFinite(v) || Math.Abs(v) > 100_000))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'point' must be [x, y] or [x, y, z] in metres.", "Pass project coordinates, for example [12.5, 3].");
        }

        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ internalPoint = projectToInternal.OfPoint(new XYZ(
            UnitUtils.ConvertToInternalUnits(point[0], UnitTypeId.Meters),
            UnitUtils.ConvertToInternalUnits(point[1], UnitTypeId.Meters),
            UnitUtils.ConvertToInternalUnits(point.Count == 3 ? point[2] : 0, UnitTypeId.Meters)));
        return (type, internalPoint);
    }

    private ManageGroupsResult Place(WriteContext<ManageGroupsRequest> context)
    {
        Document document = context.Document.Document;
        (GroupType type, XYZ point) = PlacementOf(document, context.Request);
        if (context.IsDryRun)
        {
            return new ManageGroupsResult(context.Request.Operation, GroupTargets.Group, [], [], [], false);
        }

        Group group;
        try
        {
            group = context.Transaction("BIMproxy: place group", () => document.Create.PlaceGroup(point, type));
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused to place the group there. " + RevitMessage.Of(ex), "Choose a point where the members fit, on the right level (z).");
        }

        context.RecordCreated(group);
        (List<ElementRef> members, bool truncated) = Members(group);
        return new ManageGroupsResult(context.Request.Operation, GroupTargets.Group, [Describe(group)], [], members, truncated);
    }

    private static List<string> AssemblyViewsOf(Document document, ManageGroupsRequest request)
    {
        _ = FindContainer(document, request, assembly: true);
        if (request.Views is not { Count: > 0 } views || views.Any(v => !AssemblyViewKinds.All.Contains(v)))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'views' must list kinds from: " + string.Join(", ", AssemblyViewKinds.All) + ".", "Pass for example [\"3d\", \"elevation_front\", \"sheet\"].");
        }

        return AssemblyViewKinds.All.Where(views.Contains).ToList();
    }

    private ManageGroupsResult MakeAssemblyViews(WriteContext<ManageGroupsRequest> context)
    {
        ManageGroupsRequest request = context.Request;
        Document document = context.Document.Document;
        List<string> kinds = AssemblyViewsOf(document, request);
        var assembly = (AssemblyInstance)FindContainer(document, request, assembly: true);
        ElementId titleBlock = request.TitleBlockId is { } tb ? new ElementId(tb) : ElementId.InvalidElementId;
        ElementId category = kinds.Contains("schedule") ? ResolveNamingCategory(document, request, MemberIds(assembly).ToList()) : ElementId.InvalidElementId;
        if (context.IsDryRun)
        {
            return new ManageGroupsResult(request.Operation, GroupTargets.Assembly, [Describe(assembly)], [], [], false, []);
        }

        var created = new List<Element>();
        try
        {
            context.Transaction("BIMproxy: assembly views", () =>
            {
                foreach (string kind in kinds)
                {
                    Element made = kind switch
                    {
                        "3d" => AssemblyViewUtils.Create3DOrthographic(document, assembly.Id),
                        "material_takeoff" => AssemblyViewUtils.CreateMaterialTakeoff(document, assembly.Id),
                        "part_list" => AssemblyViewUtils.CreatePartList(document, assembly.Id),
                        "schedule" => AssemblyViewUtils.CreateSingleCategorySchedule(document, assembly.Id, category),
                        "sheet" => AssemblyViewUtils.CreateSheet(document, assembly.Id, titleBlock),
                        _ => AssemblyViewUtils.CreateDetailSection(document, assembly.Id, DetailOrientation(kind)),
                    };
                    created.Add(made);
                }
            });
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused a view of the assembly. " + RevitMessage.Of(ex),
                "A view kind exists once per assembly: remove the ones it has, and check 'titleBlockId'.");
        }

        foreach (Element element in created)
        {
            context.RecordCreated(element);
        }

        return new ManageGroupsResult(request.Operation, GroupTargets.Assembly, [Describe(assembly)], [], [], false, created.Select(RevitElements.ToRef).ToList());
    }

    private static AssemblyDetailViewOrientation DetailOrientation(string kind) => kind switch
    {
        "elevation_front" => AssemblyDetailViewOrientation.ElevationFront,
        "elevation_back" => AssemblyDetailViewOrientation.ElevationBack,
        "elevation_left" => AssemblyDetailViewOrientation.ElevationLeft,
        "elevation_right" => AssemblyDetailViewOrientation.ElevationRight,
        "elevation_top" => AssemblyDetailViewOrientation.ElevationTop,
        "elevation_bottom" => AssemblyDetailViewOrientation.ElevationBottom,
        "section_a" => AssemblyDetailViewOrientation.DetailSectionA,
        "section_b" => AssemblyDetailViewOrientation.DetailSectionB,
        _ => AssemblyDetailViewOrientation.HorizontalDetail,
    };

    private static IReadOnlyDictionary<string, Contracts.Model.ModelText> IdDetails(string key, IEnumerable<ElementId> ids) =>
        ErrorDetails.Technical((key, string.Join(", ", ids.Take(20).Select(id => RevitElements.ToInt64(id).ToString(CultureInfo.InvariantCulture)))));

    private GroupInfo Describe(Element container)
    {
        ElementId typeId = container.GetTypeId();
        string name = container switch
        {
            Group group => group.GroupType?.Name ?? string.Empty,
            AssemblyInstance assembly => assembly.AssemblyTypeName,
            _ => container.Name,
        };
        return new GroupInfo(RevitElements.ToRef(container), _text.Create(name, DataClass.Technical), RevitElements.ToInt64(typeId), MemberIds(container).Count);
    }
}
