// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Vision;

/// <summary>A section volume: transform and local box, in internal feet.</summary>
public sealed record SectionVolume(BoundingBoxXYZ Box);

/// <summary>Creates the views of the vision tools.</summary>
public static class VisionViews
{
    /// <summary>Creates a 3D view with a section box and an orientation.</summary>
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

    /// <summary>Creates a section view, or a detail section when <paramref name="type"/> is a detail view type.</summary>
    public static ViewSection CreateSection(Document document, SectionVolume volume, int scale, ViewFamilyType type)
    {
        ViewSection view = type.ViewFamily == ViewFamily.Detail
            ? ViewSection.CreateDetail(document, type.Id, volume.Box)
            : ViewSection.CreateSection(document, type.Id, volume.Box);
        VisionGeometry.NameTemporary(view);
        ShowLatestPhase(document, view);
        view.Scale = scale;
        view.DetailLevel = ViewDetailLevel.Fine;
        return view;
    }

    /// <summary>
    /// Frames a view on a box, in the transaction of the capture (rolled back): a crop in the plane of a plan, section or
    /// elevation (its depth is kept), a section box in a 3D view (its orientation is kept).
    /// </summary>
    public static void Frame(View view, XYZ min, XYZ max)
    {
        try
        {
            if (view is View3D view3D)
            {
                view3D.SetSectionBox(new BoundingBoxXYZ { Min = min, Max = max });
                view3D.IsSectionBoxActive = true;
                return;
            }

            BoundingBoxXYZ crop = view.CropBox ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "This view cannot be framed.", "Capture it whole, without 'elementIds' or 'box'.");
            Transform toView = crop.Transform.Inverse;
            List<XYZ> corners = [];
            foreach (double x in new[] { min.X, max.X })
            {
                foreach (double y in new[] { min.Y, max.Y })
                {
                    foreach (double z in new[] { min.Z, max.Z })
                    {
                        corners.Add(toView.OfPoint(new XYZ(x, y, z)));
                    }
                }
            }

            crop.Min = new XYZ(corners.Min(c => c.X), corners.Min(c => c.Y), crop.Min.Z);
            crop.Max = new XYZ(corners.Max(c => c.X), corners.Max(c => c.Y), crop.Max.Z);
            view.CropBox = crop;
            view.CropBoxActive = true;
            view.CropBoxVisible = false;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused to frame this view.", "Capture it whole, without 'elementIds' or 'box', or try another view.", ex);
        }
    }

    /// <summary>Gets the ids among <paramref name="ids"/> that the view does not show (hidden, other level, outside its range or its frame).</summary>
    public static List<long> NotVisibleIn(Document document, View view, IReadOnlyCollection<ElementId> ids)
    {
        document.Regenerate();
        HashSet<ElementId> shown = new FilteredElementCollector(document, view.Id)
            .WherePasses(new ElementIdSetFilter([.. ids]))
            .ToElementIds()
            .ToHashSet();
        return [.. ids.Where(id => !shown.Contains(id)).Select(RevitElements.ToInt64).OrderBy(id => id)];
    }

    /// <summary>
    /// Gets the model width the image covers, in metres: the active crop, otherwise the view outline at its scale; null
    /// for a 3D view and for a view with no extent.
    /// </summary>
    public static double? HorizontalExtentMetres(View view)
    {
        if (view is View3D)
        {
            return null;
        }

        double feet;
        if (view.CropBoxActive && view.CropBox is { } crop)
        {
            feet = crop.Max.X - crop.Min.X;
        }
        else
        {
            BoundingBoxUV outline = view.Outline;
            feet = (outline.Max.U - outline.Min.U) * Math.Max(view.Scale, 1);
        }

        return feet > 0 ? UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters) : null;
    }

    /// <summary>Sets a new view to the latest phase.</summary>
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
    /// Creates a view kept in the model: one transaction group assimilated into a single undo entry named after the tool, then
    /// the view gets a unique name.
    /// </summary>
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
