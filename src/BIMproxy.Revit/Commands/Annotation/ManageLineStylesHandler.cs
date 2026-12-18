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
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>manage_line_styles</c> (annotation, Write): creates.</summary>
public sealed class ManageLineStylesHandler : RevitWriteHandler<ManageLineStylesRequest, ManageLineStylesResult>
{
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    public ManageLineStylesHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => LineStyleTools.ManageLineStyles;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageLineStylesRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageLineStylesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageLineStylesResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageLineStylesResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageLineStylesRequest> context)
    {
        IReadOnlyList<LineStylePlanner.PlannedOperation> planned = LineStylePlanner.Plan(context.Document.Document, context.Request, _categories);
        int created = planned.Count(p => p.Outcome == LineStylePlanner.Created);
        int updated = planned.Count(p => p.Outcome == LineStylePlanner.Updated) + planned.Sum(p => p.MovedCurves);
        int deleted = planned.Count(p => p.Outcome == LineStylePlanner.Deleted);
        return new WritePlan(
            created,
            updated,
            deleted,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Line styles: {0} operation(s), {1} created, {2} changed, {3} deleted.", planned.Count, created, updated, deleted),
            AlwaysConfirm: deleted > 0);
    }

    /// <inheritdoc />
    protected override ManageLineStylesResult Apply(WriteContext<ManageLineStylesRequest> context)
    {
        Document document = context.Document.Document;
        IReadOnlyList<LineStylePlanner.PlannedOperation> planned = LineStylePlanner.Plan(document, context.Request, _categories);
        var results = new List<LineStyleOperationResult>(planned.Count);

        if (context.IsDryRun)
        {
            // A dry run opens no transaction: it reports the validated plan.
            results.AddRange(planned.Select(p => Result(p, null, p.MovedCurves)));
            return Summary(results);
        }

        var createdStyles = new HashSet<long>();
        context.Transaction("BIMproxy: manage line styles", () =>
        {
            foreach (LineStylePlanner.PlannedOperation operation in planned)
            {
                try
                {
                    results.Add(ApplyOne(context, document, operation, createdStyles));
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw Refused(operation, ex);
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw Failed(operation, ex);
                }
            }
        });

        return Summary(results);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageLineStylesRequest> context, WriteChangeSnapshot changes) =>
        !context.IsDryRun && context.Request.Operations.Any(o => o.Op is LineStyleOperations.DeleteStyle or LineStyleOperations.DeletePattern)
            ? UndoAvailability.Unavailable(DeleteElementsHandler.DeletionsUndoReason)
            : base.BuildUndoHook(context, changes);

    private static ManageLineStylesResult Summary(List<LineStyleOperationResult> results) =>
        new(
            results,
            results.Count(r => r.Outcome == LineStylePlanner.Created),
            results.Count(r => r.Outcome == LineStylePlanner.Updated),
            results.Count(r => r.Outcome == LineStylePlanner.Deleted));

    private static BimproxyException Refused(LineStylePlanner.PlannedOperation operation, Exception ex) =>
        new(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): Revit refused it ({2}).", operation.Index, operation.Op, ex.GetType().Name),
            "Check the values: names must be unique and valid, patterns must be valid. Nothing was changed.",
            RevitDetails(operation, ex));

    private static BimproxyException Failed(LineStylePlanner.PlannedOperation operation, Exception ex) =>
        new(
            ErrorCodes.RevitFailure,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): Revit could not do it ({2}).", operation.Index, operation.Op, ex.GetType().Name),
            "The document may be in a state Revit does not allow for this change. Nothing was changed.",
            RevitDetails(operation, ex));

    // The Revit exception type and message are model-independent text that tells what Revit objected to.
    private static IReadOnlyDictionary<string, Contracts.Model.ModelText> RevitDetails(LineStylePlanner.PlannedOperation operation, Exception ex) =>
        ErrorDetails.Technical(
            ("operationIndex", operation.Index.ToString(CultureInfo.InvariantCulture)),
            ("revitException", ex.GetType().FullName ?? ex.GetType().Name),
            ("revitMessage", RevitMessage.Of(ex)));

    private static BimproxyException CurveRefused(LineStylePlanner.PlannedOperation operation, CurveElement curve, Exception ex) =>
        new(
            ErrorCodes.RevitFailure,
            string.Format(
                CultureInfo.InvariantCulture,
                "Operation {0} ({1}): Revit refused to give curve element {2} the replacement line style ({3}).",
                operation.Index,
                operation.Op,
                RevitElements.ToInt64(curve.Id),
                ex.GetType().Name),
            "This curve cannot use that line style (for example a model line with a detail-only style). Pick another 'replaceWith'. Nothing was changed.",
            ErrorDetails.Technical(
                ("operationIndex", operation.Index.ToString(CultureInfo.InvariantCulture)),
                ("elementId", RevitElements.ToInt64(curve.Id).ToString(CultureInfo.InvariantCulture)),
                ("revitException", ex.GetType().FullName ?? ex.GetType().Name),
                ("revitMessage", RevitMessage.Of(ex))));

    private static BimproxyException Missing(LineStylePlanner.PlannedOperation operation, string what) =>
        new(
            ErrorCodes.RevitFailure,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): the {2} is not in the document any more.", operation.Index, operation.Op, what),
            "Retry the request. Nothing was changed.");

    private LineStyleOperationResult Result(LineStylePlanner.PlannedOperation operation, ElementRef? element, int moved) =>
        new(operation.Index, operation.Op, _text.Create(operation.NewName ?? operation.Name, DataClass.Technical), operation.Outcome, element, moved);

    private LineStyleOperationResult ApplyOne(WriteContext<ManageLineStylesRequest> context, Document document, LineStylePlanner.PlannedOperation operation, HashSet<long> createdStyles)
    {
        switch (operation.Op)
        {
            case LineStyleOperations.CreatePattern:
                return ApplyPattern(context, document, operation);
            case LineStyleOperations.CreateStyle:
            case LineStyleOperations.UpdateStyle:
                return ApplyStyle(context, document, operation, createdStyles);
            case LineStyleOperations.DeleteStyle:
                return ApplyDeleteStyle(document, operation);
            case LineStyleOperations.UpdateCategoryStyle:
            case LineStyleOperations.CreateSubcategory:
                return ApplyCategoryStyle(context, document, operation, createdStyles);
            default:
                return ApplyDeletePattern(document, operation);
        }
    }

    private LineStyleOperationResult ApplyPattern(WriteContext<ManageLineStylesRequest> context, Document document, LineStylePlanner.PlannedOperation operation)
    {
        List<LinePatternSegment> segments = LineStyleSupport.ToSegments(operation.Kinds!, operation.Lengths!);

        LinePatternElement? existing = LineStyleSupport.FindPattern(document, operation.Name);
        if (existing is not null)
        {
            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(existing.Id),
                existing.UniqueId,
                UndoOperationKind.RestoreLineStyle,
                ParameterKey: LineStyleSupport.KeySegments,
                StringValue: LineStyleSupport.EncodeSegments(existing.GetLinePattern().GetSegments())));
            var replacement = new LinePattern(existing.Name);
            replacement.SetSegments(segments);
            existing.SetLinePattern(replacement);
            context.RecordModified(existing);
            return Result(operation with { Outcome = LineStylePlanner.Updated }, RevitElements.ToRef(existing), 0);
        }

        var pattern = new LinePattern(operation.Name);
        pattern.SetSegments(segments);
        LinePatternElement created = LinePatternElement.Create(document, pattern);
        context.RecordCreated(created);
        return Result(operation with { Outcome = LineStylePlanner.Created }, RevitElements.ToRef(created), 0);
    }

    private LineStyleOperationResult ApplyStyle(WriteContext<ManageLineStylesRequest> context, Document document, LineStylePlanner.PlannedOperation operation, HashSet<long> createdStyles)
    {
        LineStyleSupport.LineStyle? style = LineStyleSupport.FindStyle(document, operation.Name);
        bool created = false;
        if (style is null)
        {
            if (operation.Op != LineStyleOperations.CreateStyle)
            {
                throw Missing(operation, "line style");
            }

            Category sub = document.Settings.Categories.NewSubcategory(LineStyleSupport.GetLinesCategory(document), operation.Name);
            GraphicsStyle graphics = sub.GetGraphicsStyle(GraphicsStyleType.Projection)
                ?? throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): Revit created the line style without a graphics style.", operation.Index, operation.Op),
                    "Create the style in Revit (Manage > Object Styles). Nothing was changed.");
            style = new LineStyleSupport.LineStyle(sub, graphics);
            created = true;
            _ = createdStyles.Add(RevitElements.ToInt64(graphics.Id));

            // Recorded first: on undo the values restored after it are applied before the style is deleted.
            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(graphics.Id),
                graphics.UniqueId,
                UndoOperationKind.RestoreLineStyle,
                ParameterKey: LineStyleSupport.KeyCreate));
        }

        Category category = style.Category;
        long id = RevitElements.ToInt64(style.Style.Id);
        bool noUndo = createdStyles.Contains(id);
        int changes = ApplyValues(context, document, operation, style, created, noUndo);

        if (operation.NewName is { } newName && !string.Equals(category.Name, newName, StringComparison.Ordinal))
        {
            string beforeName = category.Name;
            RecordStyleUndo(context, style.Style, LineStyleSupport.KeyName, noUndo, operation, stringValue: beforeName);

            LineStyleSupport.Rename(document, category, style.Style, newName);
            context.RecordChange(id, "name", Text(beforeName), Text(newName));
            changes++;
        }

        if (created)
        {
            return Result(operation with { Outcome = LineStylePlanner.Created }, RevitElements.ToRef(style.Style), 0);
        }

        if (changes == 0)
        {
            return Result(operation with { Outcome = Unchanged }, RevitElements.ToRef(style.Style), 0);
        }

        context.RecordModified(style.Style);
        return Result(operation with { Outcome = LineStylePlanner.Updated }, RevitElements.ToRef(style.Style), 0);
    }

    // A style created by this call is deleted as a whole on undo: its values need no inverse.
    private int ApplyValues(
        WriteContext<ManageLineStylesRequest> context,
        Document document,
        LineStylePlanner.PlannedOperation operation,
        LineStyleSupport.LineStyle style,
        bool created,
        bool noUndo)
    {
        Category category = style.Category;
        long id = RevitElements.ToInt64(style.Style.Id);
        int changes = 0;

        if (operation.Color is { } color)
        {
            Color target = new(color.Red, color.Green, color.Blue);
            Color before = category.LineColor;
            if (created || !before.IsValid || before.Red != target.Red || before.Green != target.Green || before.Blue != target.Blue)
            {
                RecordStyleUndo(context, style.Style, LineStyleSupport.KeyColor, noUndo, operation, intValue: PackColor(before));
                category.LineColor = target;
                context.RecordChange(id, "color", Text(LineStyleSupport.ToHex(before)), Text(color.ToString()));
                changes++;
            }
        }

        if (operation.Weight is { } weight)
        {
            int? before = LineStyleSupport.WeightOf(category);
            if (created || before != weight)
            {
                RecordStyleUndo(context, style.Style, LineStyleSupport.KeyWeight, noUndo, operation, intValue: before);
                category.SetLineWeight(weight, GraphicsStyleType.Projection);
                context.RecordChange(id, "projectionWeight", Text(before?.ToString(CultureInfo.InvariantCulture)), Text(weight.ToString(CultureInfo.InvariantCulture)));
                changes++;
            }
        }

        if (operation.CutWeight is { } cutWeight)
        {
            int? before = category.GetLineWeight(GraphicsStyleType.Cut);
            if (created || before != cutWeight)
            {
                RecordStyleUndo(context, style.Style, LineStyleSupport.KeyCutWeight, noUndo, operation, intValue: before);
                category.SetLineWeight(cutWeight, GraphicsStyleType.Cut);
                context.RecordChange(id, "cutWeight", Text(before?.ToString(CultureInfo.InvariantCulture)), Text(cutWeight.ToString(CultureInfo.InvariantCulture)));
                changes++;
            }
        }

        if (operation.MaterialId is { } materialId)
        {
            long before = category.Material is { } current ? RevitElements.ToInt64(current.Id) : -1;
            if (created || before != materialId)
            {
                RecordStyleUndo(context, style.Style, LineStyleSupport.KeyMaterial, noUndo, operation, elementIdValue: before);
                category.Material = document.GetElement(new ElementId(materialId)) as Material;
                context.RecordChange(id, "material", Text(before < 0 ? null : before.ToString(CultureInfo.InvariantCulture)), Text(materialId.ToString(CultureInfo.InvariantCulture)));
                changes++;
            }
        }

        if (operation.Pattern is { } patternName)
        {
            ElementId target = ResolvePatternId(document, operation, patternName);
            ElementId before = category.GetLinePatternId(GraphicsStyleType.Projection);
            if (created || before != target)
            {
                RecordStyleUndo(context, style.Style, LineStyleSupport.KeyPattern, noUndo, operation, elementIdValue: before == ElementId.InvalidElementId ? null : RevitElements.ToInt64(before));
                category.SetLinePatternId(target, GraphicsStyleType.Projection);
                context.RecordChange(id, "pattern", Text(LineStyleSupport.PatternName(document, before)), Text(patternName));
                changes++;
            }
        }

        return changes;
    }

    private LineStyleOperationResult ApplyCategoryStyle(WriteContext<ManageLineStylesRequest> context, Document document, LineStylePlanner.PlannedOperation operation, HashSet<long> createdStyles)
    {
        bool created = operation.Outcome == LineStylePlanner.Created;
        Category target;
        if (created)
        {
            Category parent = Category.GetCategory(document, new ElementId(operation.ParentCategoryId)) ?? throw Missing(operation, "category");
            target = document.Settings.Categories.NewSubcategory(parent, operation.Name);
        }
        else
        {
            target = Category.GetCategory(document, new ElementId(operation.CategoryId)) ?? throw Missing(operation, "category");
        }

        GraphicsStyle graphics = target.GetGraphicsStyle(GraphicsStyleType.Projection)
            ?? throw new BimproxyException(
                ErrorCodes.RevitFailure,
                string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): the category has no graphics style.", operation.Index, operation.Op),
                "Change it in Revit (Manage > Object Styles). Nothing was changed.");
        var style = new LineStyleSupport.LineStyle(target, graphics);
        long id = RevitElements.ToInt64(graphics.Id);
        if (created)
        {
            _ = createdStyles.Add(id);

            // Recorded first: on undo the values restored after it are applied before the subcategory is deleted.
            context.RecordUndoOperation(new UndoOperation(id, graphics.UniqueId, UndoOperationKind.RestoreLineStyle, ParameterKey: LineStyleSupport.KeyCreate));
        }

        int changes = ApplyValues(context, document, operation, style, created, createdStyles.Contains(id));
        if (created)
        {
            return Result(operation, RevitElements.ToRef(graphics), 0);
        }

        if (changes == 0)
        {
            return Result(operation with { Outcome = Unchanged }, RevitElements.ToRef(graphics), 0);
        }

        context.RecordModified(graphics);
        return Result(operation, RevitElements.ToRef(graphics), 0);
    }

    private LineStyleOperationResult ApplyDeleteStyle(Document document, LineStylePlanner.PlannedOperation operation)
    {
        LineStyleSupport.LineStyle style = LineStyleSupport.FindStyle(document, operation.Name) ?? throw Missing(operation, "line style");
        int moved = 0;
        if (operation.ReplaceWith is { } replaceWith)
        {
            LineStyleSupport.LineStyle target = LineStyleSupport.FindStyle(document, replaceWith) ?? throw Missing(operation, "replacement line style");
            foreach (CurveElement curve in LineStyleSupport.CurvesUsing(document, style.Style))
            {
                try
                {
                    curve.LineStyle = target.Style;
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw CurveRefused(operation, curve, ex);
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw CurveRefused(operation, curve, ex);
                }

                moved++;
            }
        }

        // Document.Delete(ElementId) on a subcategory id removes the line style.
        _ = document.Delete(style.Category.Id);
        return Result(operation, null, moved);
    }

    private LineStyleOperationResult ApplyDeletePattern(Document document, LineStylePlanner.PlannedOperation operation)
    {
        LinePatternElement pattern = LineStyleSupport.FindPattern(document, operation.Name) ?? throw Missing(operation, "line pattern");
        _ = document.Delete(pattern.Id);
        return Result(operation, null, 0);
    }

    private static ElementId ResolvePatternId(Document document, LineStylePlanner.PlannedOperation operation, string patternName)
    {
        if (string.Equals(patternName, LineStyleSupport.SolidName, StringComparison.OrdinalIgnoreCase))
        {
            return LinePatternElement.GetSolidPatternId();
        }

        return LineStyleSupport.FindPattern(document, patternName)?.Id ?? throw Missing(operation, "line pattern");
    }

    private static int PackColor(Color color) =>
        color is null || !color.IsValid ? -1 : (color.Red << 16) | (color.Green << 8) | color.Blue;

    private static void RecordStyleUndo(
        WriteContext<ManageLineStylesRequest> context,
        GraphicsStyle style,
        string key,
        bool noUndo,
        LineStylePlanner.PlannedOperation operation,
        int? intValue = null,
        long? elementIdValue = null,
        string? stringValue = null)
    {
        if (noUndo)
        {
            return;
        }

        // The plan refuses what cannot be captured; this guards against a value that changed since.
        if (intValue is null && elementIdValue is null && stringValue is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): the current {2} of the style cannot be read, so the change could not be undone.", operation.Index, operation.Op, key),
                "Change this style in Revit (Manage > Object Styles). Nothing was changed.",
                ErrorDetails.Technical(("operationIndex", operation.Index.ToString(CultureInfo.InvariantCulture)), ("reason", "not_restorable")));
        }

        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(style.Id),
            style.UniqueId,
            UndoOperationKind.RestoreLineStyle,
            ParameterKey: key,
            IntValue: intValue,
            ElementIdValue: elementIdValue,
            StringValue: stringValue));
    }

    private ParameterData? Text(string? value) =>
        value is null ? null : ParameterData.FromText(_text.Create(value, DataClass.Technical));

    private const string Unchanged = "unchanged";
}
