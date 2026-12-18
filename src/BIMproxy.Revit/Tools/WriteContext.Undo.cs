// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Tools;

public sealed partial class WriteContext<TRequest>
{
    /// <summary>Records one inverse undo operation before a value is modified.</summary>
    public void RecordUndoOperation(UndoOperation operation)
    {
        if (operation is null)
        {
            throw new ArgumentNullException(nameof(operation));
        }

        _undoOperations.Add(operation);
        _host?.RecordUndoOperationFromStep(operation);
    }

    /// <summary>Captures the current value of <paramref name="parameter"/> as an undo operation without recording it.</summary>
    public UndoOperation? CaptureUndoParameter(Element element, Parameter parameter, string parameterKey, bool isTypeParameter)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);
        return CaptureParameter(element, parameter, parameterKey, isTypeParameter);
    }

    /// <summary>Captures the current value of <paramref name="parameter"/> so <c>undo_action</c> can restore it later.</summary>
    public void RecordUndoParameter(Element element, Parameter parameter, string parameterKey, bool isTypeParameter)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        if (parameter is null)
        {
            throw new ArgumentNullException(nameof(parameter));
        }

        EnsureEditable(element);

        UndoOperation? op = CaptureParameter(element, parameter, parameterKey, isTypeParameter);
        if (op is not null)
        {
            RecordUndoOperation(op);
        }
    }

    private static UndoOperation? CaptureParameter(Element element, Parameter parameter, string parameterKey, bool isTypeParameter)
    {
        long id = RevitElements.ToInt64(element.Id);
        string uniqueId = element.UniqueId;

        // The undo clears it again where Revit allows it (see UndoApplier).
        if (!parameter.HasValue && parameter.StorageType != StorageType.None)
        {
            return new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.Unset);
        }

        return parameter.StorageType switch
        {
            StorageType.String => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.Text,
                StringValue: parameter.AsString() ?? string.Empty),
            StorageType.Integer => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.WholeNumber,
                IntValue: parameter.AsInteger()),
            StorageType.Double => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.RealNumber,
                DoubleValue: parameter.AsDouble()),
            StorageType.ElementId => new UndoOperation(
                id,
                uniqueId,
                UndoOperationKind.SetParameter,
                ParameterKey: parameterKey,
                IsTypeParameter: isTypeParameter,
                ValueKind: UndoValueKind.ElementId,
                ElementIdValue: parameter.AsElementId() is { } eid ? RevitElements.ToInt64(eid) : -1L),
            _ => null,
        };
    }

    /// <summary>Captures the current <c>Element.Name</c> before renaming.</summary>
    public void RecordUndoElementName(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(element.Id),
            element.UniqueId,
            UndoOperationKind.SetElementName,
            ValueKind: UndoValueKind.Text,
            StringValue: element.Name));
    }

    /// <summary>Captures the current <c>Level.Elevation</c> (internal feet) before moving a level.</summary>
    public void RecordUndoLevelElevation(Level level)
    {
        if (level is null)
        {
            throw new ArgumentNullException(nameof(level));
        }

        EnsureEditable(level);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(level.Id),
            level.UniqueId,
            UndoOperationKind.SetLevelElevation,
            ValueKind: UndoValueKind.RealNumber,
            DoubleValue: level.Elevation));
    }

    /// <summary>
    /// Captures the current <c>LocationCurve</c> line endpoints (internal feet) before moving a curve-based element.
    /// </summary>
    public void RecordUndoLocationLine(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);

        if (element.Location is LocationCurve { Curve: Line line })
        {
            XYZ a = line.GetEndPoint(0);
            XYZ b = line.GetEndPoint(1);
            RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(element.Id),
                element.UniqueId,
                UndoOperationKind.SetLocationLine,
                PointA: [a.X, a.Y, a.Z],
                PointB: [b.X, b.Y, b.Z]));
        }
    }

    /// <summary>Captures the current element type id before calling <c>Element.ChangeTypeId</c>.</summary>
    public void RecordUndoTypeId(Element element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        EnsureEditable(element);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(element.Id),
            element.UniqueId,
            UndoOperationKind.SetTypeId,
            ValueKind: UndoValueKind.ElementId,
            ElementIdValue: RevitElements.ToInt64(element.GetTypeId())));
    }

    /// <summary>Records a wall flip inverse operation before calling <c>Wall.Flip()</c>.</summary>
    public void RecordUndoFlipWall(Wall wall)
    {
        if (wall is null)
        {
            throw new ArgumentNullException(nameof(wall));
        }

        EnsureEditable(wall);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(wall.Id),
            wall.UniqueId,
            UndoOperationKind.FlipWall));
    }

    /// <summary>Captures the current <c>View.ViewTemplateId</c> before applying or removing a template.</summary>
    public void RecordUndoViewTemplate(View view)
    {
        if (view is null)
        {
            throw new ArgumentNullException(nameof(view));
        }

        EnsureEditable(view);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(view.Id),
            view.UniqueId,
            UndoOperationKind.SetViewTemplateId,
            ValueKind: UndoValueKind.ElementId,
            ElementIdValue: RevitElements.ToInt64(view.ViewTemplateId)));
    }

    /// <summary>Captures the current <c>View.Scale</c> before changing view scale.</summary>
    public void RecordUndoViewScale(View view)
    {
        if (view is null)
        {
            throw new ArgumentNullException(nameof(view));
        }

        EnsureEditable(view);

        RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(view.Id),
            view.UniqueId,
            UndoOperationKind.SetViewScale,
            ValueKind: UndoValueKind.WholeNumber,
            IntValue: view.Scale));
    }

    internal void PruneUndoOperations(Func<UndoOperation, bool> keep)
    {
        for (int i = _undoOperations.Count - 1; i >= 0; i--)
        {
            if (!keep(_undoOperations[i]))
            {
                _undoOperations.RemoveAt(i);
            }
        }
    }
}
