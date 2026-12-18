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
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Sheets;

/// <summary>Handler for <c>manage_sheets</c> (sheets, Write): duplicate, placeholders.</summary>
public sealed class ManageSheetsHandler : RevitWriteHandler<ManageSheetsRequest, ManageSheetsResult>
{
    private const int MaxItems = 50;

    private readonly ModelTextFactory _text;
    private readonly ElementParameterResolver _resolver;

    /// <summary>Initializes a new instance.</summary>
    public ManageSheetsHandler(ToolHandlerServices services, ModelTextFactory text, ElementParameterResolver resolver)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SheetManagementTools.ManageSheets;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageSheetsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageSheetsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageSheetsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageSheetsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageSheetsRequest> context)
    {
        Document document = context.Document.Document;
        ManageSheetsRequest request = context.Request;
        switch (request.Operation)
        {
            case SheetOperations.Duplicate:
                {
                    (ViewSheet sheet, SheetDuplicateOption option) = PrepareDuplicate(document, request);
                    int views = option == SheetDuplicateOption.DuplicateEmptySheet ? 0 : sheet.GetAllViewports().Count * 2;
                    return new WritePlan(1 + views, 0, 0, DeletedElementKinds.None, "Duplicate a sheet.");
                }

            case SheetOperations.Placeholder:
                {
                    List<PlaceholderSpec> specs = PreparePlaceholders(document, request);
                    return new WritePlan(specs.Count, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Create {0} placeholder sheet(s).", specs.Count));
                }

            case SheetOperations.SetTitleBlockParameters:
                {
                    List<ResolvedValue> values = PrepareValues(document, request, out _);
                    return new WritePlan(0, values.Select(v => v.Target.Id).Distinct().Count(), 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Set {0} sheet parameter(s).", values.Count));
                }

            case SheetOperations.AlignViewports:
                {
                    List<AlignMove> moves = PrepareAlignment(document, request, out _);
                    return new WritePlan(0, moves.Count, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Align {0} viewport(s).", moves.Count));
                }

            case SheetOperations.AssignGuideGrid:
                {
                    int count = PrepareGuideGrid(document, request).Sheets.Count;
                    return new WritePlan(0, count, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Change the guide grid of {0} sheet(s).", count));
                }

            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override ManageSheetsResult Apply(WriteContext<ManageSheetsRequest> context)
    {
        Document document = context.Document.Document;
        ManageSheetsRequest request = context.Request;
        return request.Operation switch
        {
            SheetOperations.Duplicate => ApplyDuplicate(context, document, request),
            SheetOperations.Placeholder => ApplyPlaceholders(context, document, request),
            SheetOperations.SetTitleBlockParameters => ApplyValues(context, document, request),
            SheetOperations.AlignViewports => ApplyAlignment(context, document, request),
            SheetOperations.AssignGuideGrid => ApplyGuideGrid(context, document, request),
            _ => throw UnknownOperation(),
        };
    }

    private static BimproxyException UnknownOperation() =>
        new(ErrorCodes.InvalidArguments, "'operation' is not supported.", "Use duplicate, placeholder, set_titleblock_parameters, align_viewports or assign_guide_grid.");

    private ManageSheetsResult ApplyDuplicate(WriteContext<ManageSheetsRequest> context, Document document, ManageSheetsRequest request)
    {
        (ViewSheet source, SheetDuplicateOption option) = PrepareDuplicate(document, request);
        var newViews = new List<View>();
        ViewSheet copy = context.Transaction("BIMproxy: duplicate sheet", () =>
        {
            var sourceViews = new HashSet<ElementId>(source.GetAllViewports().Select(id => ((Viewport)document.GetElement(id)).ViewId));
            ElementId newId;
            try
            {
                newId = source.Duplicate(option);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit cannot duplicate this sheet.", "Try duplicateViews 'none', or duplicate it in Revit.", ex);
            }

            ViewSheet created = document.GetElement(newId) as ViewSheet
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not return the duplicated sheet.", "Retry, or duplicate it in Revit.");
            if (request.Number is not null)
            {
                created.SheetNumber = request.Number.Trim();
            }

            if (request.Name is not null)
            {
                created.Name = request.Name;
            }

            // Views made by the duplication: views on the copy that are not on the source, plus their dependents.
            foreach (ElementId viewportId in created.GetAllViewports())
            {
                if (document.GetElement(viewportId) is Viewport { } viewport
                    && !sourceViews.Contains(viewport.ViewId)
                    && document.GetElement(viewport.ViewId) is View view)
                {
                    newViews.Add(view);
                    foreach (ElementId dependentId in view.GetDependentViewIds())
                    {
                        if (document.GetElement(dependentId) is View dependent && newViews.All(v => v.Id != dependent.Id))
                        {
                            newViews.Add(dependent);
                        }
                    }
                }
            }

            return created;
        });

        context.RecordCreated(copy);
        foreach (View view in newViews)
        {
            context.RecordCreated(view);
        }

        return new ManageSheetsResult(request.Operation, [SheetWriteHelpers.ToSheetInfo(copy, _text)], 1, []);
    }

    private ManageSheetsResult ApplyPlaceholders(WriteContext<ManageSheetsRequest> context, Document document, ManageSheetsRequest request)
    {
        List<PlaceholderSpec> specs = PreparePlaceholders(document, request);
        List<ViewSheet> created = context.Transaction("BIMproxy: create placeholder sheets", () =>
        {
            var sheets = new List<ViewSheet>(specs.Count);
            foreach (PlaceholderSpec spec in specs)
            {
                ViewSheet placeholder = ViewSheet.CreatePlaceholder(document);
                placeholder.SheetNumber = spec.Number.Trim();
                placeholder.Name = spec.Name;
                sheets.Add(placeholder);
            }

            return sheets;
        });

        foreach (ViewSheet sheet in created)
        {
            context.RecordCreated(sheet);
        }

        return new ManageSheetsResult(request.Operation, created.Select(s => SheetWriteHelpers.ToSheetInfo(s, _text)).ToList(), created.Count, []);
    }

    private ManageSheetsResult ApplyValues(WriteContext<ManageSheetsRequest> context, Document document, ManageSheetsRequest request)
    {
        ViewSheet sheet = SheetWriteHelpers.ResolveSheet(document, request.SheetId ?? 0);
        List<ResolvedValue> values = PrepareValues(document, request, out _);
        int applied = 0;

        context.Transaction("BIMproxy: set title block parameters", () =>
        {
            foreach (ResolvedValue value in values)
            {
                Parameter parameter = value.Slot.Parameter;
                if (SetParametersHandler.IsAlreadyEqual(parameter, value.Converted))
                {
                    continue;
                }

                ParameterData? before = Describe(parameter);
                context.RecordUndoParameter(value.Target, parameter, value.Slot.CanonicalId, isTypeParameter: false);
                SetParametersHandler.ApplyValue(parameter, value.Converted, value.Slot.CanonicalId, RevitElements.ToInt64(value.Target.Id));
                context.RecordModified(value.Target);
                context.RecordChange(value.Target.Id, value.Slot.CanonicalId, before, Describe(parameter));
                applied++;
            }
        });

        return new ManageSheetsResult(request.Operation, [SheetWriteHelpers.ToSheetInfo(sheet, _text)], applied, []);
    }

    private static IEnumerable<Element> GuideGrids(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return [.. collector.OfCategory(BuiltInCategory.OST_GuideGrid).WhereElementIsNotElementType()];
    }

    private static (List<ViewSheet> Sheets, Element? Grid) PrepareGuideGrid(Document document, ManageSheetsRequest request)
    {
        if (request.SheetIds is not { Count: > 0 and <= MaxItems } ids)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'sheetIds' must hold 1 to 50 sheets.", "Call list_sheets and pass the ids of the sheets.");
        }

        List<ViewSheet> sheets = [.. ids.Distinct().Select(id => SheetWriteHelpers.ResolveSheet(document, id))];
        Element? grid = null;
        if (request.GuideGridId is { } gridId)
        {
            List<Element> all = [.. GuideGrids(document)];
            grid = all.FirstOrDefault(g => RevitElements.ToInt64(g.Id) == gridId)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'guideGridId' is not a guide grid of this model.",
                    all.Count == 0 ? "The model has no guide grid: create one in Revit (View > Guide Grid)." : "Use one of the guide grids in 'details.guideGrids'.",
                    ErrorDetails.Technical(("guideGrids", string.Join(", ", all.Select(g => RevitElements.ToInt64(g.Id).ToString(CultureInfo.InvariantCulture) + " " + g.Name)))));
        }

        if (sheets.Any(s => s.get_Parameter(BuiltInParameter.SHEET_GUIDE_GRID) is not { IsReadOnly: false }))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A sheet takes no guide grid (placeholder sheet).", "Pass sheets with a title block.");
        }

        return (sheets, grid);
    }

    private ManageSheetsResult ApplyGuideGrid(WriteContext<ManageSheetsRequest> context, Document document, ManageSheetsRequest request)
    {
        (List<ViewSheet> sheets, Element? grid) = PrepareGuideGrid(document, request);
        ElementId target = grid?.Id ?? ElementId.InvalidElementId;
        int changed = 0;
        context.Transaction("BIMproxy: guide grid", () =>
        {
            foreach (ViewSheet sheet in sheets)
            {
                Parameter parameter = sheet.get_Parameter(BuiltInParameter.SHEET_GUIDE_GRID)!;
                if (parameter.AsElementId() == target)
                {
                    continue;
                }

                context.RecordUndoParameter(sheet, parameter, nameof(BuiltInParameter.SHEET_GUIDE_GRID), isTypeParameter: false);
                _ = parameter.Set(target);
                context.RecordModified(sheet);
                changed++;
            }
        });

        return new ManageSheetsResult(request.Operation, [.. sheets.Select(s => SheetWriteHelpers.ToSheetInfo(s, _text))], changed, []);
    }

    private ManageSheetsResult ApplyAlignment(WriteContext<ManageSheetsRequest> context, Document document, ManageSheetsRequest request)
    {
        List<AlignMove> moves = PrepareAlignment(document, request, out bool scalesDiffer);
        if (scalesDiffer)
        {
            context.Warn(
                "viewport_scales_differ",
                "The views have different scales, so only the chosen crop point lines up, not the whole drawing.");
        }

        context.Transaction("BIMproxy: align viewports", () =>
        {
            foreach (AlignMove move in moves)
            {
                ViewSetupSupport.RecordViewportCenter(context, move.Viewport);

                move.Viewport.SetBoxCenter(move.NewCentre);
            }
        });

        var results = new List<ViewportMove>(moves.Count);
        var sheets = new List<ViewSheet>();
        foreach (AlignMove move in moves)
        {
            context.RecordModified(move.Viewport);
            ViewSheet sheet = (ViewSheet)document.GetElement(move.Viewport.SheetId);
            if (!sheets.Any(s => s.Id == sheet.Id))
            {
                sheets.Add(sheet);
            }

            XYZ after = move.Viewport.GetBoxCenter();
            results.Add(new ViewportMove(
                RevitElements.ToRef(move.Viewport),
                RevitElements.ToRef(sheet),
                new SheetPoint(SheetWriteHelpers.ToMetres(move.OldCentre.X), SheetWriteHelpers.ToMetres(move.OldCentre.Y)),
                new SheetPoint(SheetWriteHelpers.ToMetres(after.X), SheetWriteHelpers.ToMetres(after.Y))));
        }

        return new ManageSheetsResult(request.Operation, sheets.Select(s => SheetWriteHelpers.ToSheetInfo(s, _text)).ToList(), results.Count, results);
    }

    private ParameterData? Describe(Parameter parameter)
    {
        if (parameter.StorageType == StorageType.String)
        {
            return parameter.AsString() is { } text ? ParameterData.FromText(_text.Create(text, DataClass.FreeText)) : null;
        }

        if (!parameter.HasValue)
        {
            return null;
        }

        string? formatted = parameter.AsValueString();
        return string.IsNullOrEmpty(formatted) ? null : ParameterData.FromText(_text.Create(formatted, DataClass.Technical));
    }

    private static (ViewSheet Sheet, SheetDuplicateOption Option) PrepareDuplicate(Document document, ManageSheetsRequest request)
    {
        ViewSheet sheet = SheetWriteHelpers.ResolveSheet(document, request.SheetId ?? 0);
        SheetDuplicateOption option = (request.DuplicateViews ?? SheetDuplicateViews.None) switch
        {
            SheetDuplicateViews.None => SheetDuplicateOption.DuplicateEmptySheet,
            SheetDuplicateViews.Dependent => SheetDuplicateOption.DuplicateSheetWithViewsAsDependent,
            SheetDuplicateViews.Duplicate => SheetDuplicateOption.DuplicateSheetWithViewsOnly,
            SheetDuplicateViews.WithDetailing => SheetDuplicateOption.DuplicateSheetWithViewsAndDetailing,
            _ => throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'duplicateViews' is not supported.",
                "Use none, dependent, duplicate or with_detailing."),
        };

        if (request.Number is not null)
        {
            ValidateNumber(request.Number);
            SheetWriteHelpers.EnsureUniqueSheetNumber(document, request.Number.Trim());
        }

        if (request.Name is not null)
        {
            _ = ViewWriteHelpers.ValidateViewName(request.Name);
        }

        return (sheet, option);
    }

    private static List<PlaceholderSpec> PreparePlaceholders(Document document, ManageSheetsRequest request)
    {
        IReadOnlyList<PlaceholderSpec> specs = request.Placeholders ?? [];
        if (specs.Count is 0 or > MaxItems)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'placeholders' must hold 1 to 50 sheets.", "Pass a number and a name for each placeholder sheet.");
        }

        var numbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PlaceholderSpec spec in specs)
        {
            ValidateNumber(spec.Number);
            _ = ViewWriteHelpers.ValidateViewName(spec.Name);
            string number = spec.Number.Trim();
            if (!numbers.Add(number))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Two placeholders use the same number.", "Give each sheet its own number.");
            }

            SheetWriteHelpers.EnsureUniqueSheetNumber(document, number);
        }

        return [.. specs];
    }

    private static void ValidateNumber(string number)
    {
        if (string.IsNullOrWhiteSpace(number) || !NamingUtils.IsValidName(number))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A sheet number is empty or contains characters prohibited by Revit.",
                "Pass a sheet number such as 'A-102' without prohibited characters (backslash : { } [ ] | ; < > ? ` ~).");
        }
    }

    private List<ResolvedValue> PrepareValues(Document document, ManageSheetsRequest request, out ViewSheet sheet)
    {
        sheet = SheetWriteHelpers.ResolveSheet(document, request.SheetId ?? 0);
        IReadOnlyList<TitleBlockValue> values = request.Values ?? [];
        if (values.Count is 0 or > MaxItems)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'values' must hold 1 to 50 parameters.", "Pass the parameters to set with their values.");
        }

        FamilyInstance? titleBlock = SheetWriteHelpers.FindTitleBlock(document, sheet);
        var resolved = new List<ResolvedValue>(values.Count);
        foreach (TitleBlockValue value in values)
        {
            if (string.IsNullOrWhiteSpace(value.Parameter))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A 'parameter' is empty.", "Pass the display name or the built-in id of the parameter.");
            }

            (Element target, ParameterSlot slot) = Resolve(document, sheet, titleBlock, value.Parameter);
            var input = new ParameterChangeInput
            {
                Id = RevitElements.ToInt64(target.Id),
                Parameter = value.Parameter,
                Value = value.Value,
                Unit = value.Unit,
            };
            ConvertedParameterValue converted = SetParametersHandler.ConvertForParameter(document, input, slot, value.Unit?.Trim());
            resolved.Add(new ResolvedValue(target, slot, converted));
        }

        return resolved;
    }

    private (Element Target, ParameterSlot Slot) Resolve(Document document, ViewSheet sheet, FamilyInstance? titleBlock, string name)
    {
        BimproxyException? first = null;
        if (titleBlock is not null)
        {
            ElementType? type = document.GetElement(titleBlock.GetTypeId()) as ElementType;
            try
            {
                ParameterSlot? slot = _resolver.ResolveRequested(titleBlock, type, [name]).FirstOrDefault(s => s.IsInstance);
                if (slot is not null)
                {
                    return (titleBlock, slot);
                }
            }
            catch (BimproxyException ex) when (ex.Code == ErrorCodes.InvalidArguments)
            {
                first = ex;
            }
        }

        try
        {
            ParameterSlot? slot = _resolver.ResolveRequested(sheet, null, [name]).FirstOrDefault(s => s.IsInstance);
            if (slot is not null)
            {
                return (sheet, slot);
            }
        }
        catch (BimproxyException ex) when (ex.Code == ErrorCodes.InvalidArguments && first is not null)
        {
            throw first;
        }

        throw first ?? new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'" + name + "' is not an instance parameter of the title block or of the sheet.",
            "Use get_parameters on the sheet to see its parameters; type parameters are not changed here.");
    }

    private static List<AlignMove> PrepareAlignment(Document document, ManageSheetsRequest request, out bool scalesDiffer)
    {
        scalesDiffer = false;
        string anchor = request.Anchor ?? ViewportAnchors.Center;
        if (anchor is not (ViewportAnchors.Center or ViewportAnchors.BottomLeft))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'anchor' is not supported.", "Use center or bottom_left.");
        }

        if (request.ReferenceViewportId is not { } referenceId || document.GetElement(new ElementId(referenceId)) is not Viewport reference)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'referenceViewportId' is not a viewport.", "Call analyze_sheet_layout to find viewport ids.");
        }

        if ((request.SheetIds is null) == (request.ViewportIds is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give either 'sheetIds' or 'viewportIds'.", "Pass the sheets, or the viewports, to line up with the reference.");
        }

        View referenceView = (View)document.GetElement(reference.ViewId);
        var targets = new List<Viewport>();
        if (request.ViewportIds is { } viewportIds)
        {
            CheckCount(viewportIds.Count, "viewportIds");
            foreach (long id in viewportIds.Distinct())
            {
                targets.Add(document.GetElement(new ElementId(id)) as Viewport
                    ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "A 'viewportIds' entry is not a viewport.", "Call analyze_sheet_layout to find viewport ids."));
            }
        }
        else
        {
            CheckCount(request.SheetIds!.Count, "sheetIds");
            foreach (long id in request.SheetIds.Distinct())
            {
                ViewSheet sheet = SheetWriteHelpers.ResolveSheet(document, id);
                List<Viewport> candidates = sheet.GetAllViewports()
                    .Select(v => (Viewport)document.GetElement(v))
                    .Where(v => v.Id != reference.Id && ((View)document.GetElement(v.ViewId)).ViewType == referenceView.ViewType)
                    .ToList();
                if (candidates.Count != 1)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        candidates.Count == 0
                            ? "A sheet has no viewport of the same view type as the reference."
                            : "A sheet has several viewports of the same view type as the reference.",
                        "Pass 'viewportIds' to say which viewports to move.",
                        ErrorDetails.Technical(("sheetId", id.ToString(CultureInfo.InvariantCulture))));
                }

                targets.Add(candidates[0]);
            }
        }

        SheetRect referenceRect = RectOf(reference);
        var moves = new List<AlignMove>();
        foreach (Viewport target in targets.Where(t => t.Id != reference.Id))
        {
            if (target.Pinned)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A viewport to move is pinned.",
                    "Unpin it in Revit first.",
                    ErrorDetails.Technical(("viewportId", RevitElements.ToInt64(target.Id).ToString(CultureInfo.InvariantCulture))));
            }

            (double dx, double dy) = SheetLayoutGeometry.AlignOffset(referenceRect, RectOf(target), anchor);
            if (Math.Abs(dx) < 1e-5 && Math.Abs(dy) < 1e-5)
            {
                continue;
            }

            XYZ old = target.GetBoxCenter();
            moves.Add(new AlignMove(target, old, old + new XYZ(SheetWriteHelpers.ToFeet(dx), SheetWriteHelpers.ToFeet(dy), 0)));
            if (document.GetElement(target.ViewId) is View view && view.Scale != referenceView.Scale)
            {
                scalesDiffer = true;
            }
        }

        return moves;
    }

    private static void CheckCount(int count, string name)
    {
        if (count is 0 or > MaxItems)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + name + "' must hold 1 to 50 ids.", "Split the call.");
        }
    }

    internal static SheetRect RectOf(Viewport viewport)
    {
        Outline outline = viewport.GetBoxOutline();
        return new SheetRect(
            SheetWriteHelpers.ToMetres(outline.MinimumPoint.X),
            SheetWriteHelpers.ToMetres(outline.MinimumPoint.Y),
            SheetWriteHelpers.ToMetres(outline.MaximumPoint.X),
            SheetWriteHelpers.ToMetres(outline.MaximumPoint.Y));
    }

    private sealed record ResolvedValue(Element Target, ParameterSlot Slot, ConvertedParameterValue Converted);

    private sealed record AlignMove(Viewport Viewport, XYZ OldCentre, XYZ NewCentre);
}
