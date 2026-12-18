// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Fabrication;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Mep;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>modify_mep</c> (mep, Write): breaks, insulation, routing rules, zones and fabrication parts.</summary>
public sealed class ModifyMepHandler : RevitWriteHandler<ModifyMepRequest, ModifyMepResult>
{
    private const double MinPieceMetres = 0.05;

    private const double MaxOffCurveMetres = 1.0;

    private const int MaxNameLength = 100;

    private static readonly BuiltInCategory[] DuctHosts =
        [BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_FlexDuctCurves];

    private static readonly BuiltInCategory[] PipeHosts =
        [BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory, BuiltInCategory.OST_FlexPipeCurves];

    // Set by Apply of the current call (calls run one at a time on the Revit thread)
    private bool _notExactlyUndoable;

    /// <summary>Initializes a new instance.</summary>
    public ModifyMepHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepEditingTools.ModifyMep;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => !_notExactlyUndoable;

    /// <inheritdoc />
    protected override JsonTypeInfo<ModifyMepRequest> RequestTypeInfo => ContractsJsonContext.Default.ModifyMepRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ModifyMepResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultModifyMepResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ModifyMepRequest> context)
    {
        Document document = context.Document.Document;
        ModifyMepRequest request = context.Request;
        switch (request.Operation)
        {
            case ModifyMepOperations.Break:
                BreakPlan b = ValidateBreak(document, request);
                return new WritePlan(b.Union ? 2 : 1, 1, 0, DeletedElementKinds.None, "Break one " + (b.Curve is Duct ? "duct" : "pipe") + " in two.");
            case ModifyMepOperations.AddInsulation:
                int hosts = ValidateAddInsulation(document, request).Hosts.Count;
                return new WritePlan(hosts, 0, 0, DeletedElementKinds.None, Count("Add {0} {1}.", hosts, Layer(request)));
            case ModifyMepOperations.SetInsulation:
                int changed = ValidateSetInsulation(document, request).Targets.Count;
                return new WritePlan(0, changed, 0, DeletedElementKinds.None, Count("Change {0} {1}.", changed, Layer(request)));
            case ModifyMepOperations.RemoveInsulation:
                List<InsulationLiningBase> removed = Targets(document, request);
                return new WritePlan(
                    0,
                    0,
                    removed.Count,
                    DeletedElementKinds.None,
                    Count("Remove {0} {1}.", removed.Count, Layer(request)),
                    OwnDeleteCount: context.CountOwn(removed.Select(t => RevitElements.ToInt64(t.Id))));
            case ModifyMepOperations.AddRoutingRule:
            case ModifyMepOperations.RemoveRoutingRule:
                RoutingPlan r = ValidateRouting(document, request);
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, (r.Add ? "Add" : "Remove") + " one routing rule of '" + request.Group + "'.");
            case ModifyMepOperations.CreateZone:
                int members = ValidateCreateZone(document, request).Spaces.Count;
                return new WritePlan(1, members, 0, DeletedElementKinds.None, Count("Create one zone with {0} space(s).", members, string.Empty));
            case ModifyMepOperations.AddSpaces:
            case ModifyMepOperations.RemoveSpaces:
                int moving = ValidateZoneSpaces(document, request).Spaces.Count;
                return new WritePlan(0, moving + 1, 0, DeletedElementKinds.None, Count("Change the spaces of one zone ({0}).", moving, string.Empty));
            case ModifyMepOperations.ConvertToFabrication:
                List<Element> design = ValidateConvert(document, request).Elements;
                return new WritePlan(
                    design.Count,
                    0,
                    design.Count,
                    DeletedElementKinds.None,
                    Count("Convert {0} design element(s) into fabrication parts; they are deleted.", design.Count, string.Empty),
                    AlwaysConfirm: true,
                    OwnDeleteCount: context.CountOwn(design.Select(e => RevitElements.ToInt64(e.Id))));
            case ModifyMepOperations.PlaceFabrication:
                _ = ValidatePlaceFabrication(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Place one fabrication part.");
            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ModifyMepRequest> context, WriteChangeSnapshot changes) =>
        _notExactlyUndoable && !context.IsDryRun
            ? UndoAvailability.Unavailable("not_exactly_undoable")
            : base.BuildUndoHook(context, changes);

    /// <inheritdoc />
    protected override ModifyMepResult Apply(WriteContext<ModifyMepRequest> context)
    {
        _notExactlyUndoable = false;
        Document document = context.Document.Document;
        ModifyMepRequest request = context.Request;
        return request.Operation switch
        {
            ModifyMepOperations.Break => Break(context, document, request),
            ModifyMepOperations.AddInsulation => AddInsulation(context, document, request),
            ModifyMepOperations.SetInsulation => SetInsulation(context, document, request),
            ModifyMepOperations.RemoveInsulation => RemoveInsulation(context, document, request),
            ModifyMepOperations.AddRoutingRule or ModifyMepOperations.RemoveRoutingRule => Routing(context, document, request),
            ModifyMepOperations.CreateZone => CreateZone(context, document, request),
            ModifyMepOperations.AddSpaces or ModifyMepOperations.RemoveSpaces => ZoneSpaces(context, document, request),
            ModifyMepOperations.ConvertToFabrication => Convert(context, document, request),
            ModifyMepOperations.PlaceFabrication => PlaceFabrication(context, document, request),
            _ => throw UnknownOperation(),
        };
    }

    private static string Count(string format, int count, string what) => string.Format(CultureInfo.InvariantCulture, format, count, what);

    private static string Layer(ModifyMepRequest request) => request.Lining == true ? "duct lining(s)" : "insulation(s)";

    private static BimproxyException UnknownOperation() => new(
        ErrorCodes.InvalidArguments,
        "'operation' is not an operation of modify_mep.",
        "Pass one of the operations listed in 'validValues'.",
        ErrorDetails.Technical(("validValues", string.Join(", ", ModifyMepOperations.All))));

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    private static BimproxyException Refused(Exception ex, string hint) => Invalid("Revit refused the change: " + RevitMessage.Of(ex), hint);

    private static string Id(Element element) => RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture);

    private static List<long> Ids(ModifyMepRequest request, string hint)
    {
        if (request.ElementIds is not { Count: > 0 and <= MepEditingTools.MaxElements } ids)
        {
            throw Invalid("'elementIds' must hold 1 to 200 ids.", hint);
        }

        return ids.Distinct().ToList();
    }

    private static Element Require(Document document, long id, string name)
    {
        Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
        return element is null or ElementType
            ? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + name + "' holds an id that is not an element of this document.",
                "Check the id with query_elements.",
                ErrorDetails.Technical((name, id.ToString(CultureInfo.InvariantCulture))))
            : element;
    }

    private void LimitUndo(WriteContext<ModifyMepRequest> context, string detail)
    {
        _notExactlyUndoable = true;
        context.Warn("not_exactly_undoable", detail + " Undo is not offered: use Ctrl+Z in Revit.");
    }

    // ---- break ----

    private static BreakPlan ValidateBreak(Document document, ModifyMepRequest request)
    {
        List<long> ids = Ids(request, "Pass the duct or pipe to break.");
        if (ids.Count != 1)
        {
            throw Invalid("'break' takes one duct or pipe in 'elementIds'.", "Break one curve per call.");
        }

        Element element = Require(document, ids[0], "elementIds");
        if (element is not (Duct or Pipe) || element.Location is not LocationCurve { Curve: Line line })
        {
            throw Invalid(
                "Only straight ducts and pipes can be broken.",
                "Flexible curves, cable trays and conduits have no break in the Revit API.");
        }

        if (request.Point is not { Count: 3 } p)
        {
            throw Invalid("'point' must be [x, y, z] in metres.", "Give a point on the curve, in project coordinates.");
        }

        XYZ given = AnalysisSupport.ToInternal(AnalysisSupport.ProjectToInternal(document), (p[0], p[1], p[2]));
        IntersectionResult projected = line.Project(given);
        XYZ point = projected.XYZPoint;
        double off = AnalysisSupport.Metres(point.DistanceTo(given));
        if (off > MaxOffCurveMetres)
        {
            throw Invalid(
                "'point' is " + MepSupport.Format(off) + " m from the curve.",
                "Give a point on the curve: list its ends with get_connectors.");
        }

        double min = AnalysisSupport.Feet(MinPieceMetres);
        if (point.DistanceTo(line.GetEndPoint(0)) < min || point.DistanceTo(line.GetEndPoint(1)) < min)
        {
            throw Invalid("'point' is at an end of the curve.", "Each part must be at least 0.05 m long.");
        }

        return new BreakPlan((MEPCurve)element, point, request.Union == true);
    }

    private static ModifyMepResult Break(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        BreakPlan plan = ValidateBreak(document, request);
        MEPCurve curve = plan.Curve;
        context.EnsureEditable(curve);

        // Recorded before the break and applied last on undo: the far end, which may move to the new curve, joins its peer again.
        foreach (Connector end in MepSupport.ConnectorsOf(curve).Where(c => c.ConnectorType == ConnectorType.End))
        {
            foreach (Connector peer in MepSupport.Peers(end))
            {
                context.RecordUndoOperation(new UndoOperation(
                    RevitElements.ToInt64(curve.Id),
                    curve.UniqueId,
                    UndoOperationKind.RestoreMepConnectivity,
                    ParameterKey: MepEditUndo.KeyReconnect,
                    IntValue: peer.Id,
                    ElementIdValue: RevitElements.ToInt64(peer.Owner.Id)));
            }
        }

        context.RecordUndoLocationLine(curve);
        (Element created, FamilyInstance? union) = context.Transaction("BIMproxy: break MEP curve", () =>
        {
            ElementId newId;
            try
            {
                newId = curve is Duct
                    ? MechanicalUtils.BreakCurve(document, curve.Id, plan.Point)
                    : PlumbingUtils.BreakCurve(document, curve.Id, plan.Point);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Give a point inside the curve, away from its ends and fittings.");
            }

            if (newId == ElementId.InvalidElementId || document.GetElement(newId) is not { } part)
            {
                throw Invalid("Revit could not break the curve at this point.", "Give a point inside the curve, away from its ends and fittings.");
            }

            FamilyInstance? fitting = null;
            if (plan.Union)
            {
                Connector? a = MepSupport.NearestFree(curve, plan.Point);
                Connector? b = MepSupport.NearestFree(part, plan.Point);
                try
                {
                    fitting = a is null || b is null ? null : document.Create.NewUnionFitting(a, b);
                }
                catch (Exception ex) when (RevitRefusal.Is(ex))
                {
                    throw Refused(ex, "The routing preferences of the type need a union; break without 'union' otherwise.");
                }

                if (fitting is null)
                {
                    throw Invalid("Revit placed no union between the two parts.", "Check the unions of the routing preferences of the type.");
                }
            }

            return (part, fitting);
        });

        // Applied first on undo, in this reverse order: the union, then the new curve, then the line is restored.
        context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(created.Id), created.UniqueId, UndoOperationKind.RestoreMepConnectivity, ParameterKey: MepEditUndo.KeyDeleteCurve));
        context.RecordCreated(created);
        var createdRefs = new List<ElementRef> { RevitElements.ToRef(created) };
        if (union is not null)
        {
            context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(union.Id), union.UniqueId, UndoOperationKind.RestoreMepConnectivity, ParameterKey: MepSupport.KeyDeleteFitting));
            context.RecordCreated(union);
            createdRefs.Add(RevitElements.ToRef(union));
        }

        context.RecordModified(curve);
        return new ModifyMepResult(request.Operation, createdRefs, [RevitElements.ToRef(curve)], [], null);
    }

    // ---- insulation and lining ----

    private static bool IsDuct(Element element) => element.Category is { } c && DuctHosts.Contains(c.BuiltInCategory);

    private static bool IsPipe(Element element) => element.Category is { } c && PipeHosts.Contains(c.BuiltInCategory);

    private static double Thickness(ModifyMepRequest request)
    {
        if (request.Thickness is not ({ } metres and > 0 and <= 1))
        {
            throw Invalid("'thickness' must be between 0 and 1 metre.", "Pass the thickness in metres, for example 0.025.");
        }

        double feet = AnalysisSupport.Feet(metres);
        return InsulationLiningBase.IsValidThickness(feet)
            ? feet
            : throw Invalid("Revit does not accept this thickness.", "Use a thickness of a few millimetres or more.");
    }

    private static ElementType? LayerType(Document document, ModifyMepRequest request, bool duct)
    {
        if (request.TypeId is not { } typeId)
        {
            return null;
        }

        ElementType? type = typeId > 0 ? document.GetElement(new ElementId(typeId)) as ElementType : null;
        bool ok = request.Lining == true
            ? type is DuctLiningType
            : duct ? type is DuctInsulationType : type is PipeInsulationType;
        return ok
            ? type
            : throw Invalid(
                "'typeId' is not a " + (request.Lining == true ? "duct lining" : duct ? "duct insulation" : "pipe insulation") + " type.",
                "list_mep_systems lists them in 'curveTypes' (kinds duct_insulation, pipe_insulation, duct_lining).");
    }

    private static (List<Element> Hosts, double Thickness, ElementType? DuctType, ElementType? PipeType) ValidateAddInsulation(Document document, ModifyMepRequest request)
    {
        bool lining = request.Lining == true;
        var hosts = Ids(request, "Pass the ducts, pipes, fittings or accessories.").Select(id => Require(document, id, "elementIds")).ToList();
        foreach (Element host in hosts)
        {
            if (!(IsDuct(host) || (!lining && IsPipe(host))))
            {
                throw Invalid(
                    "Element " + Id(host) + " cannot take " + (lining ? "duct lining" : "insulation") + ".",
                    lining ? "Lining goes on ducts, duct fittings and duct accessories." : "Insulation goes on ducts, pipes and their fittings and accessories.");
            }

            ICollection<ElementId> existing = lining ? InsulationLiningBase.GetLiningIds(document, host.Id) : InsulationLiningBase.GetInsulationIds(document, host.Id);
            if (existing.Count > 0)
            {
                throw Invalid("Element " + Id(host) + " already has " + (lining ? "lining" : "insulation") + ".", "Use 'set_insulation' to change its type or thickness.");
            }
        }

        double thickness = Thickness(request);
        bool anyDuct = hosts.Any(IsDuct);
        bool anyPipe = hosts.Any(IsPipe);
        if (request.TypeId is not null && anyDuct && anyPipe)
        {
            throw Invalid("One 'typeId' cannot fit both ducts and pipes.", "Insulate ducts and pipes in two calls, or omit 'typeId' for the default types.");
        }

        return (hosts, thickness, anyDuct ? LayerType(document, request, duct: true) : null, anyPipe ? LayerType(document, request, duct: false) : null);
    }

    private static ModifyMepResult AddInsulation(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        (List<Element> hosts, double thickness, ElementType? ductType, ElementType? pipeType) = ValidateAddInsulation(document, request);
        bool lining = request.Lining == true;
        List<Element> created = context.Transaction(lining ? "BIMproxy: add duct lining" : "BIMproxy: add insulation", () =>
        {
            var list = new List<Element>();
            foreach (Element host in hosts)
            {
                try
                {
                    list.Add(lining
                        ? DuctLining.Create(document, host.Id, ductType?.Id ?? ElementId.InvalidElementId, thickness)
                        : IsDuct(host)
                            ? DuctInsulation.Create(document, host.Id, ductType?.Id ?? ElementId.InvalidElementId, thickness)
                            : PipeInsulation.Create(document, host.Id, pipeType?.Id ?? ElementId.InvalidElementId, thickness));
                }
                catch (Exception ex) when (RevitRefusal.Is(ex))
                {
                    throw Refused(ex, "The model may have no " + (lining ? "lining" : "insulation") + " type: pass 'typeId'.");
                }
            }

            return list;
        });

        foreach (Element element in created)
        {
            // Undo removes the layer of the host by its kind: a layer removed and made again later (new id) goes too.
            InsulationLiningBase layer = (InsulationLiningBase)element;
            Element host = document.GetElement(layer.HostElementId);
            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(host.Id),
                host.UniqueId,
                UndoOperationKind.RestoreMepConnectivity,
                ParameterKey: MepEditUndo.KeyDeleteLayer,
                StringValue: MepEditUndo.LayerKind(layer)));
            context.RecordCreated(element);
        }

        return new ModifyMepResult(request.Operation, created.Select(RevitElements.ToRef).ToList(), [], [], null);
    }

    /// <summary>Resolves insulation (or lining) elements, given directly or through their hosts.</summary>
    private static List<InsulationLiningBase> Targets(Document document, ModifyMepRequest request)
    {
        bool lining = request.Lining == true;
        var result = new Dictionary<long, InsulationLiningBase>();
        foreach (long id in Ids(request, "Pass the insulated elements or their insulation."))
        {
            Element element = Require(document, id, "elementIds");
            if (element is InsulationLiningBase layer)
            {
                if ((layer is DuctLining) != lining)
                {
                    throw Invalid("Element " + Id(element) + " is " + (lining ? "insulation, not lining" : "duct lining, not insulation") + ".", "Pass 'lining': true for duct lining.");
                }

                result[id] = layer;
                continue;
            }

            if (!IsDuct(element) && !IsPipe(element))
            {
                throw Invalid("Element " + Id(element) + " is neither insulation, lining nor an element that takes them.", "Pass ducts, pipes, fittings, accessories or their insulation.");
            }

            foreach (ElementId layerId in lining ? InsulationLiningBase.GetLiningIds(document, element.Id) : InsulationLiningBase.GetInsulationIds(document, element.Id))
            {
                if (document.GetElement(layerId) is InsulationLiningBase found)
                {
                    result[RevitElements.ToInt64(layerId)] = found;
                }
            }
        }

        return result.Count > 0
            ? result.OrderBy(p => p.Key).Select(p => p.Value).ToList()
            : throw Invalid("None of the elements has " + (lining ? "lining" : "insulation") + ".", "Use 'add_insulation' first.");
    }

    private static (List<InsulationLiningBase> Targets, double? Thickness, ElementType? Type) ValidateSetInsulation(Document document, ModifyMepRequest request)
    {
        if (request.TypeId is null && request.Thickness is null)
        {
            throw Invalid("'set_insulation' needs 'typeId' or 'thickness'.", "Pass the new type, the new thickness in metres, or both.");
        }

        List<InsulationLiningBase> targets = Targets(document, request);
        double? thickness = request.Thickness is null ? null : Thickness(request);
        ElementType? type = null;
        if (request.TypeId is not null)
        {
            bool ducts = targets.Any(t => t is DuctInsulation or DuctLining);
            bool pipes = targets.Any(t => t is PipeInsulation);
            if (ducts && pipes)
            {
                throw Invalid("One 'typeId' cannot fit both duct and pipe insulation.", "Change them in two calls.");
            }

            type = LayerType(document, request, duct: ducts);
        }

        return (targets, thickness, type);
    }

    private static ModifyMepResult SetInsulation(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        (List<InsulationLiningBase> targets, double? thickness, ElementType? type) = ValidateSetInsulation(document, request);
        context.Transaction("BIMproxy: change insulation", () =>
        {
            foreach (InsulationLiningBase target in targets)
            {
                try
                {
                    if (type is not null && target.GetTypeId() != type.Id)
                    {
                        context.RecordUndoTypeId(target);
                        _ = target.ChangeTypeId(type.Id);
                    }

                    if (thickness is { } feet)
                    {
                        context.RecordUndoOperation(new UndoOperation(
                            RevitElements.ToInt64(target.Id),
                            target.UniqueId,
                            UndoOperationKind.RestoreMepConnectivity,
                            ParameterKey: MepEditUndo.KeyInsulationThickness,
                            DoubleValue: target.Thickness));
                        target.Thickness = feet;
                    }
                }
                catch (Exception ex) when (RevitRefusal.Is(ex))
                {
                    throw Refused(ex, "Check the type and the thickness.");
                }
            }
        });

        foreach (InsulationLiningBase target in targets)
        {
            context.RecordModified(target);
        }

        return new ModifyMepResult(request.Operation, [], targets.Select(RevitElements.ToRef).ToList(), [], null);
    }

    private static ModifyMepResult RemoveInsulation(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        List<InsulationLiningBase> targets = Targets(document, request);
        context.EnsureEditable(targets.ToArray());
        List<long> ids = targets.Select(t => RevitElements.ToInt64(t.Id)).ToList();
        var hosts = new List<Element>();
        context.Transaction("BIMproxy: remove insulation", () =>
        {
            // Undo makes each layer again on its host, with the same type and thickness (a new element id).
            foreach (InsulationLiningBase target in targets)
            {
                Element host = document.GetElement(target.HostElementId);
                hosts.Add(host);
                context.RecordUndoOperation(new UndoOperation(
                    RevitElements.ToInt64(host.Id),
                    host.UniqueId,
                    UndoOperationKind.RestoreMepConnectivity,
                    ParameterKey: MepEditUndo.KeyRecreateLayer,
                    StringValue: MepEditUndo.LayerKind(target),
                    DoubleValue: target.Thickness,
                    ElementIdValue: RevitElements.ToInt64(target.GetTypeId())));
            }

            try
            {
                _ = document.Delete(targets.Select(t => t.Id).ToList());
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Check that the insulation is not pinned or in a group.");
            }
        });

        foreach (Element host in hosts)
        {
            context.RecordModified(host);
        }

        return new ModifyMepResult(request.Operation, [], hosts.Select(RevitElements.ToRef).ToList(), ids, null);
    }

    // ---- routing preferences ----

    private static RoutingPlan ValidateRouting(Document document, ModifyMepRequest request)
    {
        bool add = request.Operation == ModifyMepOperations.AddRoutingRule;
        MEPCurveType type = (request.TypeId is { } typeId && typeId > 0 ? document.GetElement(new ElementId(typeId)) : null) switch
        {
            DuctType duct => duct,
            PipeType pipe => pipe,
            _ => throw Invalid("'typeId' is not a duct or pipe type.", "list_mep_systems lists them in 'curveTypes'."),
        };
        RoutingPreferenceManager manager = type.RoutingPreferenceManager
            ?? throw Invalid("This type has no routing preferences.", "Pick another duct or pipe type.");
        if (MepVocabulary.RoutingGroupToRevit(request.Group) is not { } groupName
            || !Enum.TryParse(groupName, out RoutingPreferenceRuleGroupType group))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'group' is not a routing group.",
                "Pass one of the groups listed in 'validValues'.",
                ErrorDetails.Technical(("validValues", string.Join(", ", RoutingGroups.All))));
        }

        int count = manager.GetNumberOfRules(group);
        int index = request.Index ?? (add ? count : -1);
        if (index < 0 || index > (add ? count : count - 1))
        {
            throw Invalid(
                "'index' must be between 0 and " + (add ? count : count - 1).ToString(CultureInfo.InvariantCulture) + " for this group.",
                add ? "Omit 'index' to add the rule last." : "Read the rules with list_mep_systems 'routingTypeId'.");
        }

        Element? part = null;
        if (add)
        {
            part = request.PartId is { } partId && partId > 0 ? document.GetElement(new ElementId(partId)) : null;
            bool fits = group == RoutingPreferenceRuleGroupType.Segments ? part is Segment : part is FamilySymbol;
            if (!fits)
            {
                throw Invalid(
                    "'partId' must be " + (group == RoutingPreferenceRuleGroupType.Segments ? "a pipe segment" : "a fitting type") + ".",
                    "Find fitting types with list_types (category of the fittings); segments are listed by the rules of a pipe type.");
            }

            if (request.MinSize is < 0 || request.MaxSize is <= 0 || (request.MinSize is { } lo && request.MaxSize is { } hi && lo > hi))
            {
                throw Invalid("'minSize' and 'maxSize' must be positive, the smaller first.", "Omit both for all sizes.");
            }
        }

        return new RoutingPlan(type, manager, group, index, add, part);
    }

    private ModifyMepResult Routing(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        RoutingPlan plan = ValidateRouting(document, request);
        context.EnsureEditable(plan.Type);
        string group = plan.Group.ToString();
        int count = context.Transaction(plan.Add ? "BIMproxy: add routing rule" : "BIMproxy: remove routing rule", () =>
        {
            try
            {
                if (plan.Add)
                {
                    var payload = new RoutingRulePayload(
                        group,
                        plan.Index,
                        RevitElements.ToInt64(plan.Part!.Id),
                        request.MinSize is { } min ? AnalysisSupport.Feet(min) : null,
                        request.MaxSize is { } max ? AnalysisSupport.Feet(max) : null,
                        string.Empty);
                    context.RecordUndoOperation(Operation(plan.Type, MepEditUndo.KeyRoutingRemove, payload.Encode()));
                    plan.Manager.AddRule(plan.Group, MepEditUndo.NewRule(payload), plan.Index);
                }
                else
                {
                    RoutingPreferenceRule rule = plan.Manager.GetRule(plan.Group, plan.Index);
                    PrimarySizeCriterion? size = rule.NumberOfCriteria > 0 ? rule.GetCriterion(0) as PrimarySizeCriterion : null;
                    if (rule.NumberOfCriteria > 1 || (rule.NumberOfCriteria == 1 && size is null))
                    {
                        LimitUndo(context, "The rule has criteria other than one size range, and undo can only add a rule back with one size range.");
                    }

                    var payload = new RoutingRulePayload(
                        group,
                        plan.Index,
                        RevitElements.ToInt64(rule.MEPPartId),
                        size?.MinimumSize,
                        size?.MaximumSize,
                        rule.Description ?? string.Empty);
                    context.RecordUndoOperation(Operation(plan.Type, MepEditUndo.KeyRoutingAdd, payload.Encode()));
                    plan.Manager.RemoveRule(plan.Group, plan.Index);
                }
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Check that the part fits the group (a tee for 'junctions', an elbow for 'elbows').");
            }

            return plan.Manager.GetNumberOfRules(plan.Group);
        });

        context.RecordModified(plan.Type);
        return new ModifyMepResult(request.Operation, [], [RevitElements.ToRef(plan.Type)], [], count);
    }

    private static UndoOperation Operation(Element element, string key, string value) =>
        new(RevitElements.ToInt64(element.Id), element.UniqueId, UndoOperationKind.RestoreMepConnectivity, ParameterKey: key, StringValue: value);

    // ---- zones ----

    private static List<Space> RequireSpaces(Document document, ModifyMepRequest request, bool required)
    {
        if (request.ElementIds is null && !required)
        {
            return [];
        }

        var spaces = new List<Space>();
        foreach (long id in Ids(request, "Pass the MEP spaces (list_spaces)."))
        {
            spaces.Add(Require(document, id, "elementIds") as Space
                ?? throw Invalid("Element " + id.ToString(CultureInfo.InvariantCulture) + " is not an MEP space.", "Pass MEP spaces (list_spaces), not rooms."));
        }

        return spaces;
    }

    private static ZonePlan ValidateCreateZone(Document document, ModifyMepRequest request)
    {
        List<Space> spaces = RequireSpaces(document, request, required: false);
        Level? level = request.LevelId is { } levelId
            ? document.GetElement(new ElementId(levelId)) as Level ?? throw Invalid("'levelId' is not a level.", "Use list_levels.")
            : spaces.FirstOrDefault()?.Level;
        if (level is null)
        {
            throw Invalid("'create_zone' needs 'levelId' or spaces.", "Pass the level of the zone or the spaces to put in it.");
        }

        if (spaces.Any(s => s.Level?.Id != level.Id))
        {
            throw Invalid("Every space of a zone must be on the level of the zone.", "Make one zone per level.");
        }

        string? name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name!.Trim();
        if (name is { Length: > MaxNameLength })
        {
            throw Invalid("'name' is longer than 100 characters.", "Use a shorter name.");
        }

        ElementType? type = null;
        if (ZoneCompatibility.HasZoneTypes)
        {
            List<ElementType> types = ZoneCompatibility.ZoneTypes(document);
            type = request.TypeId is { } typeId
                ? types.FirstOrDefault(t => RevitElements.ToInt64(t.Id) == typeId) ?? throw Invalid("'typeId' is not a space-based zone type.", "list_mep_systems lists them in 'curveTypes' (kind zone).")
                : types.FirstOrDefault() ?? throw Invalid("The model has no space-based zone type.", "Create one in Revit (Systems tab, Zone), then call again.");
        }

        ElementId phase = spaces.FirstOrDefault()?.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;
        if (phase == ElementId.InvalidElementId && document.Phases.Size > 0)
        {
            phase = document.Phases.get_Item(document.Phases.Size - 1).Id;
        }

        return new ZonePlan(null, spaces, level, phase, name, type);
    }

    private ModifyMepResult CreateZone(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        ZonePlan plan = ValidateCreateZone(document, request);
        context.EnsureEditable(plan.Spaces.ToArray());
        RecordFormerZones(context, plan.Spaces);
        Element zone = context.Transaction("BIMproxy: create zone", () =>
        {
            try
            {
                return ZoneCompatibility.Create(document, plan.Level!, plan.Phase, plan.Name, plan.Type, plan.Spaces);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Zone names cannot hold { } [ ] | ; < > ? ` ~.");
            }
        });

        context.RecordCreated(zone);
        foreach (Space space in plan.Spaces)
        {
            context.RecordModified(space);
        }

        return new ModifyMepResult(request.Operation, [RevitElements.ToRef(zone)], plan.Spaces.Select(RevitElements.ToRef).ToList(), [], null);
    }

    // Deleting a new zone sends its spaces to the default zone, not back to a zone they were in before.
    private void RecordFormerZones(WriteContext<ModifyMepRequest> context, IEnumerable<Space> spaces)
    {
        foreach (Space space in spaces)
        {
            if (ZoneCompatibility.ZoneOf(space) is { } former && !ZoneCompatibility.IsDefaultZone(former))
            {
                LimitUndo(context, "Space " + Id(space) + " was in zone " + Id(former) + ": deleting the new zone on undo would put it in the default zone, not back in zone " + Id(former) + ".");
                return;
            }
        }
    }

    private static ZonePlan ValidateZoneSpaces(Document document, ModifyMepRequest request)
    {
        Element zone = (request.ZoneId is { } zoneId && zoneId > 0 ? document.GetElement(new ElementId(zoneId)) : null) is { } found && ZoneCompatibility.IsZone(found)
            ? found
            : throw Invalid("'zoneId' is not an HVAC zone of this document.", "Find zones with query_elements (category OST_HVAC_Zones).");
        List<Space> spaces = RequireSpaces(document, request, required: true);
        HashSet<long> current = ZoneCompatibility.SpaceIds(zone);
        bool add = request.Operation == ModifyMepOperations.AddSpaces;
        foreach (Space space in spaces)
        {
            bool inside = current.Contains(RevitElements.ToInt64(space.Id));
            if (add == inside)
            {
                throw Invalid("Space " + Id(space) + (add ? " is already in the zone." : " is not in the zone."), "Read the zone with get_element.");
            }
        }

        return new ZonePlan(zone, spaces, null, ElementId.InvalidElementId, null, null);
    }

    private static ModifyMepResult ZoneSpaces(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        ZonePlan plan = ValidateZoneSpaces(document, request);
        Element zone = plan.Zone!;
        bool add = request.Operation == ModifyMepOperations.AddSpaces;
        context.EnsureEditable(plan.Spaces.Cast<Element>().Append(zone).ToArray());
        context.Transaction(add ? "BIMproxy: add spaces to zone" : "BIMproxy: remove spaces from zone", () =>
        {
            try
            {
                if (add)
                {
                    string pairs = string.Join(",", plan.Spaces.Select(s => Id(s) + ":" + (ZoneCompatibility.ZoneOf(s) is { } former ? Id(former) : "-1")));
                    context.RecordUndoOperation(Operation(zone, MepEditUndo.KeyZoneAdd, pairs));
                    ZoneCompatibility.AddSpaces(zone, plan.Spaces);
                }
                else
                {
                    context.RecordUndoOperation(Operation(zone, MepEditUndo.KeyZoneRemove, MepVocabulary.JoinIds(plan.Spaces.Select(s => RevitElements.ToInt64(s.Id)))));
                    ZoneCompatibility.RemoveSpaces(zone, plan.Spaces);
                }
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "The spaces must be on the level of the zone.");
            }
        });

        context.RecordModified(zone);
        foreach (Space space in plan.Spaces)
        {
            context.RecordModified(space);
        }

        return new ModifyMepResult(request.Operation, [], plan.Spaces.Cast<Element>().Append(zone).Select(RevitElements.ToRef).ToList(), [], null);
    }

    // ---- fabrication ----

    private static FabricationService RequireService(Document document, ModifyMepRequest request)
    {
        IList<FabricationService>? services = FabricationConfiguration.GetFabricationConfiguration(document)?.GetAllLoadedServices();
        if (services is not { Count: > 0 })
        {
            throw Invalid(
                "The model has no fabrication configuration or no loaded service.",
                "Load a fabrication configuration and its services in Revit (MEP Fabrication Settings), then call again.");
        }

        return services.FirstOrDefault(s => s.ServiceId == request.ServiceId)
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'serviceId' is not a loaded fabrication service.",
                "list_mep_systems lists them in 'fabricationServices'.",
                ErrorDetails.Technical(("validValues", string.Join(", ", services.Select(s => s.ServiceId.ToString(CultureInfo.InvariantCulture))))));
    }

    private static (List<Element> Elements, FabricationService Service) ValidateConvert(Document document, ModifyMepRequest request)
    {
        var elements = Ids(request, "Pass the ducts, pipes and fittings to convert.").Select(id => Require(document, id, "elementIds")).ToList();
        foreach (Element element in elements)
        {
            if (element is FabricationPart || !(IsDuct(element) || IsPipe(element)))
            {
                throw Invalid("Element " + Id(element) + " is not a duct, pipe or fitting of the design model.", "Pass ducts, pipes, fittings and accessories.");
            }
        }

        return (elements, RequireService(document, request));
    }

    private ModifyMepResult Convert(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        (List<Element> elements, FabricationService service) = ValidateConvert(document, request);
        context.EnsureEditable(elements.ToArray());
        List<long> designIds = elements.Select(e => RevitElements.ToInt64(e.Id)).ToList();
        List<Element> parts = context.Transaction("BIMproxy: convert to fabrication", () =>
        {
            DesignToFabricationConverter converter;
            DesignToFabricationConverterResult result;
            try
            {
                converter = new DesignToFabricationConverter(document);
                result = converter.Convert(new HashSet<ElementId>(elements.Select(e => e.Id)), service.ServiceId);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "The service must fit the domain of every element (ductwork or pipework).");
            }

            LimitUndo(context, "The conversion deleted the design elements: undo would only delete the fabrication parts, not bring the design elements back.");
            if (result != DesignToFabricationConverterResult.Success)
            {
                context.Warn("partial_conversion", "Some elements could not be converted: they keep open connectors. Check them with find_mep_issues.");
            }

            return converter.GetConvertedFabricationParts().Select(document.GetElement).Where(e => e is not null).OrderBy(e => RevitElements.ToInt64(e.Id)).ToList();
        });

        foreach (Element part in parts)
        {
            context.RecordCreated(part);
        }

        return new ModifyMepResult(request.Operation, parts.Select(RevitElements.ToRef).ToList(), [], designIds.Where(id => document.GetElement(new ElementId(id)) is null).ToList(), null);
    }

    private static (FabricationServiceButton Button, int Condition, Level Level, XYZ Point) ValidatePlaceFabrication(Document document, ModifyMepRequest request)
    {
        FabricationService service = RequireService(document, request);
        if (request.Button is not { Count: 2 } button || !service.IsValidPaletteIndex(button[0]) || !service.IsValidButtonIndex(button[0], button[1]))
        {
            throw Invalid("'button' is not [palette, button] of this service.", "list_mep_systems lists the buttons in 'fabricationServices'.");
        }

        FabricationServiceButton found = service.GetButton(button[0], button[1]);
        if (found.IsAHanger)
        {
            throw Invalid("Hangers are not placed at a point.", "Pick a button of a duct or pipe part.");
        }

        int condition = request.Condition ?? 0;
        if (condition < 0 || condition >= found.ConditionCount)
        {
            throw Invalid("'condition' must be between 0 and " + (found.ConditionCount - 1).ToString(CultureInfo.InvariantCulture) + ".", "Omit it for the first condition.");
        }

        Level level = (request.LevelId is { } levelId ? document.GetElement(new ElementId(levelId)) as Level : null)
            ?? throw Invalid("'levelId' is not a level.", "Use list_levels.");
        if (request.Point is not { Count: 3 } p)
        {
            throw Invalid("'point' must be [x, y, z] in metres.", "Give where the part goes, in project coordinates.");
        }

        return (found, condition, level, AnalysisSupport.ToInternal(AnalysisSupport.ProjectToInternal(document), (p[0], p[1], p[2])));
    }

    private static ModifyMepResult PlaceFabrication(WriteContext<ModifyMepRequest> context, Document document, ModifyMepRequest request)
    {
        (FabricationServiceButton button, int condition, Level level, XYZ point) = ValidatePlaceFabrication(document, request);
        FabricationPart part = context.Transaction("BIMproxy: place fabrication part", () =>
        {
            try
            {
                FabricationPart created = FabricationPart.Create(document, button, condition, level.Id);
                document.Regenerate();
                XYZ shift = point - created.Origin;
                if (!shift.IsZeroLength())
                {
                    ElementTransformUtils.MoveElement(document, created.Id, shift);
                }

                return created;
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Reload the services of the fabrication configuration in Revit if the part type is missing.");
            }
        });

        context.RecordCreated(part);
        return new ModifyMepResult(request.Operation, [RevitElements.ToRef(part)], [], [], null);
    }

    private sealed record BreakPlan(MEPCurve Curve, XYZ Point, bool Union);

    private sealed record RoutingPlan(MEPCurveType Type, RoutingPreferenceManager Manager, RoutingPreferenceRuleGroupType Group, int Index, bool Add, Element? Part);

    private sealed record ZonePlan(Element? Zone, List<Space> Spaces, Level? Level, ElementId Phase, string? Name, ElementType? Type);
}
