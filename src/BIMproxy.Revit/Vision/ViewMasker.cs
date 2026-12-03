// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Vision;

/// <summary>
/// First privacy barrier of the vision tools: hides everything that carries text before export
/// (docs/adr/0019-vision.md §2). Runs inside a transaction of the rolled-back capture group: the view is restored.
/// </summary>
public static class ViewMasker
{
    /// <summary>Masked item: annotation categories (tags, text, dimensions, symbols...).</summary>
    public const string Annotations = "annotations";

    /// <summary>Masked item: imported CAD.</summary>
    public const string Imports = "imports";

    /// <summary>Masked item: raster images.</summary>
    public const string RasterImages = "rasterImages";

    /// <summary>Masked item: title blocks.</summary>
    public const string TitleBlocks = "titleBlocks";

    /// <summary>Masked item: model text elements.</summary>
    public const string ModelTexts = "modelText";

    /// <summary>Masked item: family instances whose family draws text (model text lives inside families).</summary>
    public const string GenericModelsWithText = "genericModelsWithText";

    // Kept visible: datums give the scale of the drawing (their names are checked by the OCR), viewports carry the
    // views of a sheet, and section boxes / crop regions are graphics only.
    private static readonly HashSet<BuiltInCategory> KeptAnnotationCategories =
    [
        BuiltInCategory.OST_Levels,
        BuiltInCategory.OST_Grids,
        BuiltInCategory.OST_Viewports,
        BuiltInCategory.OST_SectionBox,
        BuiltInCategory.OST_CLines,
    ];

    /// <summary>Masks a view. Must run inside an open transaction.</summary>
    /// <param name="document">Document of the view.</param>
    /// <param name="view">View or sheet to mask.</param>
    /// <param name="masked">Collects what was masked.</param>
    public static void Mask(Document document, View view, ISet<string> masked)
    {
        if (view.ViewTemplateId != ElementId.InvalidElementId)
        {
            // A template locks visibility settings; detaching it is rolled back with the capture group.
            view.ViewTemplateId = ElementId.InvalidElementId;
        }

        foreach (Category category in document.Settings.Categories)
        {
            if (category.CategoryType != CategoryType.Annotation
                || KeptAnnotationCategories.Contains(category.BuiltInCategory)
                || !view.CanCategoryBeHidden(category.Id))
            {
                continue;
            }

            view.SetCategoryHidden(category.Id, true);
            _ = masked.Add(category.BuiltInCategory == BuiltInCategory.OST_TitleBlocks ? TitleBlocks : Annotations);
        }

        HideCategory(document, view, BuiltInCategory.OST_TitleBlocks, TitleBlocks, masked);
        HideCategory(document, view, BuiltInCategory.OST_RasterImages, RasterImages, masked);

        // Imported CAD, model text and any text element left visible are hidden one by one.
        List<ElementId> toHide = new FilteredElementCollector(document, view.Id)
            .WhereElementIsNotElementType()
            .Where(e => e is ImportInstance or ModelText or TextElement)
            .Where(e => e.CanBeHidden(view))
            .Select(e => e.Id)
            .ToList();
        if (toHide.Count > 0)
        {
            bool hasImports = toHide.Any(id => document.GetElement(id) is ImportInstance);
            bool hasModelText = toHide.Any(id => document.GetElement(id) is ModelText);
            view.HideElements(toHide);
            if (hasImports)
            {
                _ = masked.Add(Imports);
            }

            if (hasModelText)
            {
                _ = masked.Add(ModelTexts);
            }
        }
    }

    /// <summary>
    /// Hides the instances whose family carries text (see <see cref="FamilyTextScanner"/>) in a view. Must run inside an
    /// open transaction of the rolled-back capture group.
    /// </summary>
    /// <param name="document">Document of the view.</param>
    /// <param name="view">View or sheet.</param>
    /// <param name="carriers">Instances whose family carries text.</param>
    /// <param name="masked">Collects what was masked.</param>
    public static void HideTextCarriers(Document document, View view, IReadOnlyCollection<ElementId> carriers, ISet<string> masked)
    {
        if (carriers.Count == 0)
        {
            return;
        }

        List<ElementId> visible = new FilteredElementCollector(document, view.Id)
            .WherePasses(new ElementIdSetFilter(new List<ElementId>(carriers)))
            .WhereElementIsNotElementType()
            .Where(e => e.CanBeHidden(view))
            .Select(e => e.Id)
            .ToList();
        if (visible.Count > 0)
        {
            view.HideElements(visible);
            _ = masked.Add(GenericModelsWithText);
        }
    }

    private static void HideCategory(Document document, View view, BuiltInCategory builtIn, string label, ISet<string> masked)
    {
        Category? category = Category.GetCategory(document, builtIn);
        if (category is not null && view.CanCategoryBeHidden(category.Id) && !view.GetCategoryHidden(category.Id))
        {
            view.SetCategoryHidden(category.Id, true);
            _ = masked.Add(label);
        }
    }
}
