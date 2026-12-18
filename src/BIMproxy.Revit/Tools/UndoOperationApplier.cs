// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Parameters;

namespace BIMproxy.Revit.Tools;

/// <summary>Applies one inverse operation of an <see cref="UndoRecord"/> to its element.</summary>
internal sealed class UndoOperationApplier
{
    private readonly ElementParameterResolver _parameterResolver;

    /// <summary>Initializes a new instance.</summary>
    public UndoOperationApplier(ElementParameterResolver parameterResolver)
    {
        _parameterResolver = parameterResolver;
    }

    /// <summary>Applies the inverse operation <paramref name="op"/> to <paramref name="element"/>.</summary>
    public void Apply(Document document, Element element, UndoOperation op, Action<string, string> warn)
    {
        switch (op.Kind)
        {
            case UndoOperationKind.SetElementName:
                if (op.StringValue is not null)
                {
                    element.Name = op.StringValue;
                }

                break;

            case UndoOperationKind.SetLevelElevation:
                if (element is Level level && op.DoubleValue is { } elevation)
                {
                    level.Elevation = elevation;
                }

                break;

            case UndoOperationKind.SetLocationLine:
                if (element.Location is LocationCurve locationCurve && op.PointA is { Length: 3 } a && op.PointB is { Length: 3 } b)
                {
                    locationCurve.Curve = Line.CreateBound(new XYZ(a[0], a[1], a[2]), new XYZ(b[0], b[1], b[2]));
                }

                break;

            case UndoOperationKind.SetLocationPoint:
                if (element.Location is LocationPoint locationPoint && op.PointA is { Length: 3 } pt)
                {
                    locationPoint.Point = new XYZ(pt[0], pt[1], pt[2]);
                }

                break;

            case UndoOperationKind.SetTypeId:
                if (op.ElementIdValue is { } typeId && typeId > 0)
                {
                    _ = element.ChangeTypeId(new ElementId(typeId));
                }

                break;

            case UndoOperationKind.FlipWall:
                if (element is Wall wall)
                {
                    wall.Flip();
                }

                break;

            case UndoOperationKind.FlipInstanceFacing:
                if (element is FamilyInstance facingInstance)
                {
                    _ = facingInstance.flipFacing();
                }

                break;

            case UndoOperationKind.FlipInstanceHand:
                if (element is FamilyInstance handInstance)
                {
                    _ = handInstance.flipHand();
                }

                break;

            case UndoOperationKind.SetViewTemplateId:
                if (element is View templateView && op.ElementIdValue is { } templateId)
                {
                    templateView.ViewTemplateId = templateId < 0 ? ElementId.InvalidElementId : new ElementId(templateId);
                }

                break;

            case UndoOperationKind.SetViewScale:
                if (element is View scaleView && op.IntValue is { } scale)
                {
                    scaleView.Scale = scale;
                }

                break;

            case UndoOperationKind.SetParameter:
                RestoreParameter(document, element, op, warn);
                break;

            case UndoOperationKind.RestoreViewGraphics:
                if (op.ParameterKey is { } key && op.StringValue is { } state)
                {
                    Commands.Views.ViewGraphicsSupport.Restore(document, element, key, state);
                }

                break;

            case UndoOperationKind.TransformElements:
                if (op.ParameterKey is not null)
                {
                    Commands.Elements.ElementTransformSupport.Undo(document, op);
                }

                break;

            case UndoOperationKind.SetPinned:
                if (op.IntValue is { } pinned)
                {
                    element.Pinned = pinned != 0;
                }

                break;

            case UndoOperationKind.JoinGeometry:
                if (op.ElementIdValue is { } otherId && op.IntValue is { } action && document.GetElement(new ElementId(otherId)) is { } other)
                {
                    Commands.Elements.ElementJoinSupport.Undo(document, element, other, action);
                }

                break;

            case UndoOperationKind.RestoreRevisions:
                Commands.Annotation.RevisionSupport.Undo(element, op);
                break;

            case UndoOperationKind.RestoreMaterial:
                Commands.Materials.MaterialSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreParameterDefinition:
                Commands.Parameters.ParameterDefinitionSupport.Undo(document, element, op, _parameterResolver);
                break;

            case UndoOperationKind.RestoreScheduleDefinition:
                Commands.Schedules.ScheduleDefinitionSupport.Undo(element, op);
                break;

            case UndoOperationKind.DissolveContainer:
                Commands.Elements.ManageGroupsHandler.Undo(element, op);
                break;

            case UndoOperationKind.RestoreMepConnectivity:
                Commands.Mep.MepSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreStructuralLoad:
                Commands.Structural.StructuralLoadSupport.Undo(element, op);
                break;

            case UndoOperationKind.RestoreLineStyle:
                Commands.Annotation.LineStyleSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreFillPattern:
                Commands.Annotation.FillPatternSupport.Undo(element, op);
                break;

            case UndoOperationKind.RestoreWallState:
                Commands.Walls.WallPlacementSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreToposolidPoints:
                Commands.Architecture.ManageToposolidHandler.Undo(element, op);
                break;

            case UndoOperationKind.RestoreCurtainGrid:
                Commands.Walls.CurtainUndo.Apply(document, element, op);
                break;

            case UndoOperationKind.CutGeometry:
                if (op.ElementIdValue is { } cutterId && op.IntValue is { } cutAction && document.GetElement(new ElementId(cutterId)) is { } cutter)
                {
                    Commands.Elements.ElementCutSupport.Undo(document, element, cutter, cutAction);
                }

                break;

            case UndoOperationKind.RestoreSketch:
                // Restored before the transaction opens, never here.
                break;

            case UndoOperationKind.RecreateRoof:
                // Made again in the loop of ApplyInverse, never here.
                break;

            case UndoOperationKind.RestoreLayers:
                Commands.Families.TypeLayerSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestorePhaseFilter:
                Commands.Phases.PhaseFilterSupport.Undo(element, op);
                break;

            case UndoOperationKind.RestoreAlignment:
                Commands.Elements.AlignFaceSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreSlabShape:
                Commands.Architecture.SlabShapeSupport.Undo(document, element, op);
                break;

            case UndoOperationKind.RestoreGrid:
                Commands.Grids.GridUndo.Apply(document, element, op);
                break;

            case UndoOperationKind.RestoreUnits:
                Commands.Documents.UnitSettingsSupport.Undo(document, op);
                break;

            case UndoOperationKind.RestoreEnergySettings:
                Commands.Documents.EnergySettingsSupport.Undo(document, op);
                break;
            case UndoOperationKind.RestoreDocumentSettings:
                Commands.Documents.DocumentSettingsSupport.Undo(document, element, op);
                break;
            case UndoOperationKind.RestoreFamily:
                Commands.Families.FamilyEditSupport.Undo(document, element, op, _parameterResolver, warn);
                break;
            case UndoOperationKind.RestoreAnalytical:
                Commands.Structural.AnalyticalSupport.Undo(element, op);
                break;
        }
    }

    private void RestoreParameter(Document document, Element element, UndoOperation op, Action<string, string> warn)
    {
        if (string.IsNullOrWhiteSpace(op.ParameterKey))
        {
            return;
        }

        Element target = element;
        ElementType? elementType = null;
        if (op.IsTypeParameter)
        {
            if (element is ElementType existingType)
            {
                target = existingType;
            }
            else
            {
                ElementId typeId = element.GetTypeId();
                elementType = typeId != ElementId.InvalidElementId ? document.GetElement(typeId) as ElementType : null;
                if (elementType is null)
                {
                    throw new BimproxyException(
                        ErrorCodes.UndoConflict,
                        "Cannot restore type parameter because the element type is missing.",
                        UndoConflictEvaluator.CtrlZHint);
                }

                target = elementType;
            }
        }

        List<ParameterSlot> resolved = _parameterResolver.ResolveRequested(target, elementType: null, [op.ParameterKey!]);
        Parameter parameter = resolved[0].Parameter;
        if (parameter.IsReadOnly)
        {
            throw new BimproxyException(
                ErrorCodes.UndoConflict,
                "Cannot restore parameter '" + op.ParameterKey + "' because it is now read-only.",
                UndoConflictEvaluator.CtrlZHint);
        }

        if (op.ValueKind == UndoValueKind.Unset)
        {
            RestoreUnsetParameter(parameter, op, warn);
            return;
        }

        bool ok = op.ValueKind switch
        {
            UndoValueKind.Text => parameter.Set(op.StringValue ?? string.Empty),
            UndoValueKind.WholeNumber when op.IntValue is { } iv => parameter.Set(iv),
            UndoValueKind.RealNumber when op.DoubleValue is { } dv => parameter.Set(dv),
            UndoValueKind.ElementId when op.ElementIdValue is { } idv => parameter.Set(idv < 0 ? ElementId.InvalidElementId : new ElementId(idv)),
            _ => false,
        };

        if (!ok)
        {
            throw new BimproxyException(
                ErrorCodes.UndoConflict,
                "Revit refused to restore the previous value of parameter '" + op.ParameterKey + "'.",
                UndoConflictEvaluator.CtrlZHint);
        }
    }

    /// <summary>Brings a parameter that had no value back to that state.</summary>
    private static void RestoreUnsetParameter(Parameter parameter, UndoOperation op, Action<string, string> warn)
    {
        if (parameter.IsShared)
        {
            try
            {
                if (parameter.ClearValue())
                {
                    return;
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Not a parameter that hides when it has no value: handled below with a warning, never silently.
            }
        }

        if (parameter.StorageType == StorageType.String && parameter.Set(string.Empty))
        {
            return;
        }

        warn(
            "undo_partial",
            "Parameter '" + op.ParameterKey + "' had no value before the action and Revit cannot clear it again; its new value was kept (the undo is partial).");
    }
}
