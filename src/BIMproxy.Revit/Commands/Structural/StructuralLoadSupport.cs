// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Reading, capturing and restoring the force and moment vectors of structural loads (units converted to kN, kN/m, kN/m2).</summary>
internal static class StructuralLoadSupport
{
    private const string StateKey = "vectors";

    /// <summary>Gets the kind name of a load, or null when the element is not a load.</summary>
    /// <param name="element">The element.</param>
    public static string? KindOf(Element element) => element switch
    {
        PointLoad => "point",
        LineLoad => "line",
        AreaLoad => "area",
        _ => null,
    };

    /// <summary>Converts a force vector given in kN, kN/m or kN/m2 to internal units.</summary>
    /// <param name="values">Components.</param>
    /// <param name="unit">The unit of the load kind.</param>
    public static XYZ ToInternal(double[] values, ForgeTypeId unit) =>
        new(
            UnitUtils.ConvertToInternalUnits(values[0], unit),
            UnitUtils.ConvertToInternalUnits(values[1], unit),
            UnitUtils.ConvertToInternalUnits(values[2], unit));

    /// <summary>Converts an internal vector to a rounded array in the given unit.</summary>
    /// <param name="vector">The internal vector.</param>
    /// <param name="unit">The target unit.</param>
    public static double[] FromInternal(XYZ vector, ForgeTypeId unit) =>
    [
        Round(UnitUtils.ConvertFromInternalUnits(vector.X, unit)),
        Round(UnitUtils.ConvertFromInternalUnits(vector.Y, unit)),
        Round(UnitUtils.ConvertFromInternalUnits(vector.Z, unit)),
    ];

    /// <summary>Gets the force unit of a load.</summary>
    /// <param name="load">The load.</param>
    public static ForgeTypeId ForceUnit(Element load) => load switch
    {
        PointLoad => UnitTypeId.Kilonewtons,
        LineLoad => UnitTypeId.KilonewtonsPerMeter,
        _ => UnitTypeId.KilonewtonsPerSquareMeter,
    };

    /// <summary>Gets the moment unit of a load (area loads have no moment).</summary>
    /// <param name="load">The load.</param>
    public static ForgeTypeId MomentUnit(Element load) => load is PointLoad ? UnitTypeId.KilonewtonMeters : UnitTypeId.KilonewtonMetersPerMeter;

    /// <summary>Reads the first force vector of a load in kN, kN/m or kN/m2.</summary>
    /// <param name="load">The load.</param>
    public static double[] Force(Element load) => FromInternal(
        load switch
        {
            PointLoad p => p.ForceVector,
            LineLoad l => l.ForceVector1,
            AreaLoad a => a.ForceVector1,
            _ => XYZ.Zero,
        },
        ForceUnit(load));

    /// <summary>Reads the first moment vector of a point or line load, or null.</summary>
    /// <param name="load">The load.</param>
    public static double[]? Moment(Element load) => load switch
    {
        PointLoad p => FromInternal(p.MomentVector, MomentUnit(load)),
        LineLoad l => FromInternal(l.MomentVector1, MomentUnit(load)),
        _ => null,
    };

    /// <summary>Builds the undo operation restoring the vectors of a load.</summary>
    /// <param name="load">The load, before the change.</param>
    public static UndoOperation CaptureOperation(Element load)
    {
        var state = new JsonObject();
        var forces = new JsonArray();
        var moments = new JsonArray();
        switch (load)
        {
            case PointLoad p:
                forces.Add(Vector(p.ForceVector));
                moments.Add(Vector(p.MomentVector));
                break;
            case LineLoad l:
                forces.Add(Vector(l.ForceVector1));
                forces.Add(Vector(l.ForceVector2));
                moments.Add(Vector(l.MomentVector1));
                moments.Add(Vector(l.MomentVector2));
                break;
            case AreaLoad a:
                forces.Add(Vector(a.ForceVector1));
                if (a.NumRefPoints > 1)
                {
                    forces.Add(Vector(a.ForceVector2));
                }

                if (a.NumRefPoints > 2)
                {
                    forces.Add(Vector(a.ForceVector3));
                }

                break;
        }

        state["f"] = forces;
        state["m"] = moments;
        return new UndoOperation(
            RevitElements.ToInt64(load.Id),
            load.UniqueId,
            UndoOperationKind.RestoreStructuralLoad,
            ParameterKey: StateKey,
            StringValue: state.ToJsonString());
    }

    /// <summary>Restores the vectors captured by <see cref="CaptureOperation"/>. Runs inside the undo transaction.</summary>
    /// <param name="element">The load.</param>
    /// <param name="operation">The undo operation.</param>
    public static void Undo(Element element, UndoOperation operation)
    {
        if (operation.StringValue is null || JsonNode.Parse(operation.StringValue) is not JsonObject state)
        {
            return;
        }

        var forces = (JsonArray)state["f"]!;
        var moments = (JsonArray)state["m"]!;
        switch (element)
        {
            case PointLoad p:
                p.ForceVector = Read(forces, 0);
                p.MomentVector = Read(moments, 0);
                break;
            case LineLoad l:
                l.ForceVector1 = Read(forces, 0);
                l.ForceVector2 = Read(forces, 1);
                l.MomentVector1 = Read(moments, 0);
                l.MomentVector2 = Read(moments, 1);
                break;
            case AreaLoad a:
                a.ForceVector1 = Read(forces, 0);
                if (forces.Count > 1)
                {
                    a.ForceVector2 = Read(forces, 1);
                }

                if (forces.Count > 2)
                {
                    a.ForceVector3 = Read(forces, 2);
                }

                break;
        }
    }

    /// <summary>
    /// Returns false when setting the force and/or moment would flatten a load whose vectors differ between its points.
    /// </summary>
    /// <param name="load">The load.</param>
    /// <param name="setsForce">True when a force is set.</param>
    /// <param name="setsMoment">True when a moment is set.</param>
    public static bool IsUniform(Element load, bool setsForce, bool setsMoment)
    {
        switch (load)
        {
            case LineLoad l:
                return (!setsForce || Same(l.ForceVector1, l.ForceVector2)) && (!setsMoment || Same(l.MomentVector1, l.MomentVector2));
            case AreaLoad a when setsForce:
                return (a.NumRefPoints < 2 || Same(a.ForceVector1, a.ForceVector2)) && (a.NumRefPoints < 3 || Same(a.ForceVector1, a.ForceVector3));
            default:
                return true;
        }
    }

    /// <summary>Compares two vectors with a tolerance of 1e-9 per component.</summary>
    /// <param name="a">First vector.</param>
    /// <param name="b">Second vector.</param>
    public static bool Same(XYZ a, XYZ b) =>
        Math.Abs(a.X - b.X) < 1e-9 && Math.Abs(a.Y - b.Y) < 1e-9 && Math.Abs(a.Z - b.Z) < 1e-9;

    /// <summary>Sets the given vectors on a load; a null argument leaves that vector as it is.</summary>
    /// <param name="load">The load.</param>
    /// <param name="force">New force in internal units, or null.</param>
    /// <param name="moment">New moment in internal units, or null.</param>
    public static void Apply(Element load, XYZ? force, XYZ? moment)
    {
        switch (load)
        {
            case PointLoad p:
                if (force is not null)
                {
                    p.ForceVector = force;
                }

                if (moment is not null)
                {
                    p.MomentVector = moment;
                }

                break;
            case LineLoad l:
                if (force is not null)
                {
                    l.ForceVector1 = force;
                    l.ForceVector2 = force;
                }

                if (moment is not null)
                {
                    l.MomentVector1 = moment;
                    l.MomentVector2 = moment;
                }

                break;
            case AreaLoad a when force is not null:
                a.ForceVector1 = force;
                if (a.NumRefPoints > 1)
                {
                    a.ForceVector2 = force;
                }

                if (a.NumRefPoints > 2)
                {
                    a.ForceVector3 = force;
                }

                break;
        }
    }

    /// <summary>Returns a representative point of an analytical element: the middle of a member, the centre of a panel.</summary>
    /// <param name="element">The analytical element.</param>
    public static XYZ? MiddleOf(AnalyticalElement element)
    {
        if (element.IsSingleCurve())
        {
            // AnalyticalElement.GetCurve: since Revit 2023.
            return element.GetCurve()?.Evaluate(0.5, true);
        }

        if (element is AnalyticalSurfaceBase surface)
        {
            var points = new List<XYZ>();
            foreach (Curve curve in surface.GetOuterContour())
            {
                points.Add(curve.GetEndPoint(0));
            }

            if (points.Count > 0)
            {
                XYZ sum = XYZ.Zero;
                foreach (XYZ p in points)
                {
                    sum += p;
                }

                return sum / points.Count;
            }
        }

        return null;
    }

    private static JsonArray Vector(XYZ v) => new(v.X, v.Y, v.Z);

    private static XYZ Read(JsonArray vectors, int index)
    {
        var v = (JsonArray)vectors[Math.Min(index, vectors.Count - 1)]!;
        return new XYZ((double)v[0]!, (double)v[1]!, (double)v[2]!);
    }

    private static double Round(double value) => Math.Round(value, 6);
}
