// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using BIMproxy.Core.Mep;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Undo keys of <c>modify_mep</c> and <c>manage_electrical</c>, applied through <see cref="MepSupport.Undo"/>.</summary>
internal static class MepEditUndo
{
    /// <summary>Undo key: connect the element again to a peer connector (ElementIdValue, IntValue).</summary>
    public const string KeyReconnect = "reconnect";

    /// <summary>Undo key: delete the curve made by a break.</summary>
    public const string KeyDeleteCurve = "deleteCurve";

    /// <summary>
    /// Undo key: make a removed insulation or lining again on the host (StringValue its kind, see <see cref="LayerKind"/>; ElementIdValue
    /// its type; DoubleValue its thickness in feet).
    /// </summary>
    public const string KeyRecreateLayer = "recreateLayer";

    /// <summary>Undo key: delete the insulation or lining of the host of the kind in StringValue.</summary>
    public const string KeyDeleteLayer = "deleteLayer";

    /// <summary>Undo key: restore the thickness of insulation or lining (DoubleValue, feet).</summary>
    public const string KeyInsulationThickness = "insulationThickness";

    /// <summary>Undo key: remove the routing rule added by the call (StringValue, a <see cref="RoutingRulePayload"/>).</summary>
    public const string KeyRoutingRemove = "routingRemove";

    /// <summary>Undo key: add again the routing rule removed by the call.</summary>
    public const string KeyRoutingAdd = "routingAdd";

    /// <summary>Undo key: remove from the zone the spaces added (StringValue, <c>spaceId:previousZoneId</c> pairs).</summary>
    public const string KeyZoneAdd = "zoneAdd";

    /// <summary>Undo key: add again to the zone the spaces removed (StringValue, ids).</summary>
    public const string KeyZoneRemove = "zoneRemove";

    /// <summary>Undo key: remove from the circuit the elements added (StringValue, ids).</summary>
    public const string KeyCircuitAdd = "circuitAdd";

    /// <summary>Undo key: add again to the circuit the elements removed (StringValue, ids).</summary>
    public const string KeyCircuitRemove = "circuitRemove";

    /// <summary>Undo key: disconnect the circuit from the panel it was connected to.</summary>
    public const string KeyCircuitDisconnect = "circuitDisconnect";

    /// <summary>Undo key: move a slot back (StringValue <c>toSlot;fromSlot</c>, on the panel schedule).</summary>
    public const string KeyPanelMove = "panelMove";

    /// <summary>Undo key: remove the spare added at slot IntValue.</summary>
    public const string KeyPanelRemoveSpare = "panelRemoveSpare";

    /// <summary>Undo key: remove the space added at slot IntValue.</summary>
    public const string KeyPanelRemoveSpace = "panelRemoveSpace";

    /// <summary>Undo key: add again the space removed at slot IntValue.</summary>
    public const string KeyPanelAddSpace = "panelAddSpace";

    /// <summary>Undo key: restore the lock of slot IntValue (DoubleValue 1 locked, 0 unlocked).</summary>
    public const string KeyPanelLock = "panelLock";

    /// <summary>Applies one undo operation of the MEP editing tools; returns false for a key it does not know.</summary>
    public static bool TryUndo(Document document, Element element, UndoOperation operation)
    {
        switch (operation.ParameterKey)
        {
            case KeyReconnect:
                Reconnect(document, element, operation);
                return true;
            case KeyDeleteCurve:
                if (element is MEPCurve && element.IsValidObject)
                {
                    _ = document.Delete(element.Id);
                }

                return true;
            case KeyDeleteLayer:
                DeleteLayer(document, element, operation.StringValue);
                return true;
            case KeyRecreateLayer:
                RecreateLayer(document, element, operation);
                return true;
            case KeyInsulationThickness:
                if (element is InsulationLiningBase insulation && operation.DoubleValue is { } thickness)
                {
                    insulation.Thickness = thickness;
                }

                return true;
            case KeyRoutingRemove:
                RoutingRemove(element, operation);
                return true;
            case KeyRoutingAdd:
                RoutingAdd(element, operation);
                return true;
            case KeyZoneAdd:
                ZoneAdd(document, element, operation);
                return true;
            case KeyZoneRemove:
                ZoneCompatibility.AddSpaces(element, Spaces(document, MepVocabulary.SplitIds(operation.StringValue)));
                return true;
            case KeyCircuitAdd:
                Circuit(document, element, operation, add: false);
                return true;
            case KeyCircuitRemove:
                Circuit(document, element, operation, add: true);
                return true;
            case KeyCircuitDisconnect:
                if (element is ElectricalSystem { BaseEquipment: not null } circuit)
                {
                    circuit.DisconnectPanel();
                }

                return true;
            case KeyPanelMove:
            case KeyPanelRemoveSpare:
            case KeyPanelRemoveSpace:
            case KeyPanelAddSpace:
            case KeyPanelLock:
                PanelSlot(element, operation);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Gets the kind of an insulation or lining element: 'duct_insulation', 'pipe_insulation' or 'duct_lining'.</summary>
    public static string LayerKind(InsulationLiningBase layer) => layer switch
    {
        DuctLining => "duct_lining",
        DuctInsulation => "duct_insulation",
        _ => "pipe_insulation",
    };

    private static void DeleteLayer(Document document, Element host, string? kind)
    {
        ICollection<ElementId> ids = kind == "duct_lining"
            ? InsulationLiningBase.GetLiningIds(document, host.Id)
            : InsulationLiningBase.GetInsulationIds(document, host.Id);
        List<ElementId> doomed = ids.Where(id => document.GetElement(id) is InsulationLiningBase layer && LayerKind(layer) == kind).ToList();
        if (doomed.Count > 0)
        {
            _ = document.Delete(doomed);
        }
    }

    private static void RecreateLayer(Document document, Element host, UndoOperation operation)
    {
        if (operation.DoubleValue is not { } thickness)
        {
            return;
        }

        ElementId type = operation.ElementIdValue is { } typeId ? new ElementId(typeId) : ElementId.InvalidElementId;
        _ = operation.StringValue switch
        {
            "duct_lining" => (Element)DuctLining.Create(document, host.Id, type, thickness),
            "duct_insulation" => DuctInsulation.Create(document, host.Id, type, thickness),
            _ => PipeInsulation.Create(document, host.Id, type, thickness),
        };
    }

    /// <summary>Finds the cell of a slot in a panel schedule, or null.</summary>
    public static (int Row, int Column)? CellOf(PanelScheduleView view, int slot)
    {
        view.GetCellsBySlotNumber(slot, out IList<int> rows, out IList<int> columns);
        return rows is { Count: > 0 } && columns is { Count: > 0 } ? (rows[0], columns[0]) : null;
    }

    private static void Reconnect(Document document, Element element, UndoOperation operation)
    {
        if (operation.ElementIdValue is not { } peerId
            || operation.IntValue is not { } peerConnectorId
            || document.GetElement(new ElementId(peerId)) is not { } peer
            || MepSupport.ManagerOf(peer)?.Lookup(peerConnectorId) is not { } target)
        {
            return;
        }

        Connector? own = MepSupport.ConnectorsOf(element)
            .Where(c => c.ConnectorType == ConnectorType.End)
            .OrderBy(c => c.Origin.DistanceTo(target.Origin))
            .FirstOrDefault();
        if (own is not null && !own.IsConnectedTo(target))
        {
            own.ConnectTo(target);
        }
    }

    private static void RoutingRemove(Element element, UndoOperation operation)
    {
        if (element is not MEPCurveType { RoutingPreferenceManager: { } manager }
            || RoutingRulePayload.Decode(operation.StringValue) is not { } rule
            || !Enum.TryParse(rule.Group, out RoutingPreferenceRuleGroupType group))
        {
            return;
        }

        if (rule.Index < manager.GetNumberOfRules(group) && RevitElements.ToInt64(manager.GetRule(group, rule.Index).MEPPartId) == rule.PartId)
        {
            manager.RemoveRule(group, rule.Index);
        }
    }

    private static void RoutingAdd(Element element, UndoOperation operation)
    {
        if (element is not MEPCurveType { RoutingPreferenceManager: { } manager }
            || RoutingRulePayload.Decode(operation.StringValue) is not { } rule
            || !Enum.TryParse(rule.Group, out RoutingPreferenceRuleGroupType group))
        {
            return;
        }

        manager.AddRule(group, NewRule(rule), Math.Min(rule.Index, manager.GetNumberOfRules(group)));
    }

    /// <summary>Builds a routing rule from its payload.</summary>
    public static RoutingPreferenceRule NewRule(RoutingRulePayload rule)
    {
        var created = new RoutingPreferenceRule(new ElementId(rule.PartId), rule.Description);
        PrimarySizeCriterion all = PrimarySizeCriterion.All();
        created.AddCriterion(new PrimarySizeCriterion(rule.MinFeet ?? all.MinimumSize, rule.MaxFeet ?? all.MaximumSize));
        return created;
    }

    private static void ZoneAdd(Document document, Element zone, UndoOperation operation)
    {
        var spaces = new List<Space>();
        var previous = new List<(Space Space, long ZoneId)>();
        foreach (string pair in (operation.StringValue ?? string.Empty).Split(','))
        {
            string[] parts = pair.Split(':');
            if (parts.Length == 2
                && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long spaceId)
                && long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long zoneId)
                && document.GetElement(new ElementId(spaceId)) is Space space)
            {
                spaces.Add(space);
                previous.Add((space, zoneId));
            }
        }

        if (spaces.Count == 0)
        {
            return;
        }

        ZoneCompatibility.RemoveSpaces(zone, spaces);

        // A space leaves its former zone when it joins another: it goes back unless Revit already put it there.
        foreach ((Space space, long zoneId) in previous)
        {
            if (zoneId > 0
                && document.GetElement(new ElementId(zoneId)) is { } former
                && ZoneCompatibility.IsZone(former)
                && !ZoneCompatibility.SpaceIds(former).Contains(RevitElements.ToInt64(space.Id)))
            {
                ZoneCompatibility.AddSpaces(former, [space]);
            }
        }
    }

    /// <summary>Resolves the spaces among ids.</summary>
    public static List<Space> Spaces(Document document, IEnumerable<long> ids) =>
        ids.Select(id => document.GetElement(new ElementId(id))).OfType<Space>().ToList();

    private static void Circuit(Document document, Element element, UndoOperation operation, bool add)
    {
        if (element is not ElectricalSystem circuit)
        {
            return;
        }

        var set = new ElementSet();
        foreach (long id in MepVocabulary.SplitIds(operation.StringValue))
        {
            if (document.GetElement(new ElementId(id)) is { } member)
            {
                _ = set.Insert(member);
            }
        }

        if (set.IsEmpty)
        {
            return;
        }

        if (add)
        {
            _ = circuit.AddToCircuit(set);
        }
        else
        {
            circuit.RemoveFromCircuit(set);
        }
    }

    private static void PanelSlot(Element element, UndoOperation operation)
    {
        if (element is not PanelScheduleView view)
        {
            return;
        }

        if (operation.ParameterKey == KeyPanelMove)
        {
            string[] parts = (operation.StringValue ?? string.Empty).Split(';');
            if (parts.Length == 2
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int from)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int to)
                && CellOf(view, from) is { } source
                && CellOf(view, to) is { } target
                && view.CanMoveSlotTo(source.Row, source.Column, target.Row, target.Column))
            {
                view.MoveSlotTo(source.Row, source.Column, target.Row, target.Column);
            }

            return;
        }

        if (operation.IntValue is not { } slot || CellOf(view, slot) is not { } cell)
        {
            return;
        }

        switch (operation.ParameterKey)
        {
            case KeyPanelRemoveSpare when view.IsSpare(cell.Row, cell.Column):
                view.RemoveSpare(cell.Row, cell.Column);
                break;
            case KeyPanelRemoveSpace when view.IsSpace(cell.Row, cell.Column):
                view.RemoveSpace(cell.Row, cell.Column);
                break;
            case KeyPanelAddSpace when !view.IsSpace(cell.Row, cell.Column):
                view.AddSpace(cell.Row, cell.Column);
                break;
            case KeyPanelLock:
                view.SetLockSlot(cell.Row, cell.Column, operation.DoubleValue is > 0.5);
                break;
        }
    }
}
