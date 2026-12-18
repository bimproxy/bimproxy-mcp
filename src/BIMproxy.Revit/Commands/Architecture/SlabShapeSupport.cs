// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Captures the shape of a floor, roof or toposolid and draws it again.</summary>
internal static class SlabShapeSupport
{
    private const double MatchFeet = 1e-4;
    private const double OffsetFeet = 1e-6;

    /// <summary>Gets the shape editor of a floor, roof or toposolid.</summary>
    internal static SlabShapeEditor? EditorOf(Element element) => element switch
    {
        Floor floor => floor.GetSlabShapeEditor(),
        RoofBase roof => roof.GetSlabShapeEditor(),
        Toposolid toposolid => toposolid.GetSlabShapeEditor(),
        _ => null,
    };

    /// <summary>Captures the shape: every point, then the drawn creases (internal feet), as <c>x,y,z;...|x1,y1,z1,x2,y2,z2;...</c>.</summary>
    internal static UndoOperation Capture(Element element, SlabShapeEditor editor)
    {
        string text = string.Empty;
        if (editor.IsEnabled)
        {
            string points = string.Join(";", editor.SlabShapeVertices.Cast<SlabShapeVertex>().Select(v => Format(v.Position)));
            string creases = string.Join(
                ";",
                editor.SlabShapeCreases.Cast<SlabShapeCrease>()
                    .Where(c => c.CreaseType != SlabShapeCreaseType.Boundary)
                    .Select(c => Format(c.Curve.GetEndPoint(0)) + "," + Format(c.Curve.GetEndPoint(1))));
            text = points + "|" + creases;
        }

        return new UndoOperation(RevitElements.ToInt64(element.Id), element.UniqueId, UndoOperationKind.RestoreSlabShape, StringValue: text, IntValue: editor.IsEnabled ? 1 : 0);
    }

    /// <summary>Gives the element its captured shape: flat, then the creases, the points and their heights drawn again.</summary>
    internal static void Undo(Document document, Element element, UndoOperation operation)
    {
        SlabShapeEditor? editor = EditorOf(element);
        if (editor is null)
        {
            return;
        }

        if (editor.IsEnabled)
        {
            editor.ResetSlabShape();
        }

        if (operation.IntValue != 1)
        {
            return;
        }

        editor.Enable();
        document.Regenerate();
        string[] parts = (operation.StringValue ?? string.Empty).Split('|');
        List<XYZ> points = Parse(parts[0]);
        List<XYZ[]> creases = Parse(parts.Length > 1 ? parts[1] : string.Empty, 6).Select(c => new[] { c[0], c[1] }).ToList();

        foreach (XYZ[] crease in creases)
        {
            SlabShapeCompatibility.AddSplitLine(editor, Vertex(document, editor, crease[0]), Vertex(document, editor, crease[1]));
        }

        foreach (XYZ point in points)
        {
            _ = Vertex(document, editor, point);
        }

        document.Regenerate();

        // Heights are read on the flat surface before any of them is applied: each one moves its neighbours.
        List<(XYZ At, double Offset)> offsets = points
            .Select(p => (At: p, Offset: p.Z - (Find(editor, p)?.Position.Z ?? p.Z)))
            .Where(t => Math.Abs(t.Offset) > OffsetFeet)
            .ToList();
        foreach ((XYZ at, double offset) in offsets)
        {
            if (Find(editor, at) is { } vertex)
            {
                editor.ModifySubElement(vertex, offset);
            }
        }
    }

    // The point of the surface at that place, added when the editor has none there.
    private static SlabShapeVertex Vertex(Document document, SlabShapeEditor editor, XYZ at)
    {
        SlabShapeVertex? found = Find(editor, at);
        if (found is not null)
        {
            return found;
        }

        _ = SlabShapeCompatibility.AddPoint(editor, new XYZ(at.X, at.Y, editor.SlabShapeVertices.Cast<SlabShapeVertex>().First().Position.Z));
        document.Regenerate();
        return Find(editor, at) ?? throw new InvalidOperationException("The shape point could not be drawn again.");
    }

    private static SlabShapeVertex? Find(SlabShapeEditor editor, XYZ at) =>
        editor.SlabShapeVertices.Cast<SlabShapeVertex>().FirstOrDefault(v => Math.Abs(v.Position.X - at.X) < MatchFeet && Math.Abs(v.Position.Y - at.Y) < MatchFeet);

    private static string Format(XYZ p) =>
        string.Join(",", new[] { p.X, p.Y, p.Z }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));

    private static List<XYZ> Parse(string text) => [.. Parse(text, 3).Select(c => c[0])];

    private static List<XYZ[]> Parse(string text, int width) => text
        .Split([';'], StringSplitOptions.RemoveEmptyEntries)
        .Select(entry =>
        {
            double[] v = [.. entry.Split(',').Select(n => double.Parse(n, CultureInfo.InvariantCulture))];
            return width == 3
                ? new[] { new XYZ(v[0], v[1], v[2]) }
                : [new XYZ(v[0], v[1], v[2]), new XYZ(v[3], v[4], v[5])];
        })
        .ToList();
}
