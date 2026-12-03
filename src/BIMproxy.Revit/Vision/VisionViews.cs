// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Revit.Vision;

/// <summary>A section volume: transform and local box, in internal feet.</summary>
/// <param name="Box">Section box with its transform (BasisZ points towards the viewer).</param>
public sealed record SectionVolume(BoundingBoxXYZ Box);

/// <summary>Creates the views of the vision tools. Must run inside an open transaction.</summary>
public static class VisionViews
{
    /// <summary>Creates a 3D view with a section box and an orientation.</summary>
    /// <param name="document">Document.</param>
    /// <param name="min">Section box minimum (internal feet).</param>
    /// <param name="max">Section box maximum (internal feet).</param>
    /// <param name="direction">Validated direction.</param>
    /// <param name="isolate">Elements to keep alone in the view, or null to show everything inside the box.</param>
    /// <returns>The view.</returns>
    public static View3D Create3D(Document document, XYZ min, XYZ max, string direction, IReadOnlyCollection<ElementId>? isolate)
    {
        View3D view = View3D.CreateIsometric(document, VisionGeometry.ViewFamilyTypeOf(document, ViewFamily.ThreeDimensional));
        VisionGeometry.NameTemporary(view);
        ShowLatestPhase(document, view);
        view.SetSectionBox(new BoundingBoxXYZ { Min = min, Max = max });
        view.IsSectionBoxActive = true;
        view.DisplayStyle = DisplayStyle.ShadingWithEdges;
        view.DetailLevel = ViewDetailLevel.Fine;
        if (Category.GetCategory(document, BuiltInCategory.OST_SectionBox) is { } boxCategory && view.CanCategoryBeHidden(boxCategory.Id))
        {
            view.SetCategoryHidden(boxCategory.Id, true);
        }

        view.SetOrientation(VisionGeometry.OrientationFor(direction, min, max));
        view.SaveOrientationAndLock();

        if (isolate is not null)
        {
            document.Regenerate();
            var keep = new HashSet<ElementId>(isolate);
            List<ElementId> others = new FilteredElementCollector(document, view.Id)
                .WhereElementIsNotElementType()
                .Where(e => !keep.Contains(e.Id) && e.CanBeHidden(view))
                .Select(e => e.Id)
                .ToList();
            if (others.Count > 0)
            {
                view.HideElements(others);
            }
        }

        return view;
    }

    /// <summary>Creates a section view.</summary>
    /// <param name="document">Document.</param>
    /// <param name="volume">Section volume.</param>
    /// <param name="scale">Scale denominator.</param>
    /// <returns>The view.</returns>
    public static ViewSection CreateSection(Document document, SectionVolume volume, int scale)
    {
        ViewSection view = ViewSection.CreateSection(document, VisionGeometry.ViewFamilyTypeOf(document, ViewFamily.Section), volume.Box);
        VisionGeometry.NameTemporary(view);
        ShowLatestPhase(document, view);
        view.Scale = scale;
        view.DetailLevel = ViewDetailLevel.Fine;
        return view;
    }

    /// <summary>
    /// Sets a new view to the latest phase: a new view may start on the first phase of the project and then show
    /// nothing built in later phases.
    /// </summary>
    /// <param name="document">Document.</param>
    /// <param name="view">New view.</param>
    public static void ShowLatestPhase(Document document, View view)
    {
        if (document.Phases.Size > 0
            && document.Phases.get_Item(document.Phases.Size - 1) is Phase latest
            && view.get_Parameter(BuiltInParameter.VIEW_PHASE) is { IsReadOnly: false } phase)
        {
            _ = phase.Set(latest.Id);
        }
    }

    /// <summary>Gets the world axis-aligned box of a section volume, in project coordinates.</summary>
    /// <param name="document">Document.</param>
    /// <param name="volume">Section volume.</param>
    /// <returns>The box.</returns>
    public static BoundingBox3D WorldBox(Document document, SectionVolume volume)
    {
        BoundingBoxXYZ box = volume.Box;
        var corners = new List<XYZ>();
        foreach (double x in new[] { box.Min.X, box.Max.X })
        {
            foreach (double y in new[] { box.Min.Y, box.Max.Y })
            {
                foreach (double z in new[] { box.Min.Z, box.Max.Z })
                {
                    corners.Add(box.Transform.OfPoint(new XYZ(x, y, z)));
                }
            }
        }

        var min = new XYZ(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Min(c => c.Z));
        var max = new XYZ(corners.Max(c => c.X), corners.Max(c => c.Y), corners.Max(c => c.Z));
        return VisionGeometry.ToProjectBox(document, min, max);
    }

    /// <summary>
    /// Creates a view kept in the model: one transaction group assimilated into a single undo entry named after the
    /// tool, then the view gets a unique name.
    /// </summary>
    /// <param name="document">Document.</param>
    /// <param name="toolName">Tool name, for the undo entry.</param>
    /// <param name="namePrefix">View name prefix.</param>
    /// <param name="create">Creates the view inside the open transaction.</param>
    /// <returns>The id of the permanent view.</returns>
    public static ElementId CreatePermanent(Document document, string toolName, string namePrefix, Func<Document, View> create)
    {
        using var group = new TransactionGroup(document, "BIMproxy: " + toolName);
        _ = group.Start();
        ElementId id;
        using (var transaction = new Transaction(document, "BIMproxy: " + toolName))
        {
            _ = transaction.Start();
            ViewCapturer.Quiet(transaction);
            View view = create(document);
            VisionGeometry.NamePermanent(document, view, namePrefix);
            id = view.Id;
            if (transaction.Commit() != TransactionStatus.Committed)
            {
                _ = group.RollBack();
                throw new BimproxyException(ErrorCodes.ViewNotCapturable, "Revit refused to create the view.", "Check the arguments (box size, direction) and retry once.");
            }
        }

        _ = group.Assimilate();
        return id;
    }
}
