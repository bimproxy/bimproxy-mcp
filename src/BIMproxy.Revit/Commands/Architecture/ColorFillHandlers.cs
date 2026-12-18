// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Commands.Annotation;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>list_color_fill_schemes</c> (architecture, Read).</summary>
public sealed class ListColorFillSchemesHandler : RevitToolHandler<ListColorFillSchemesRequest, ListColorFillSchemesResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ListColorFillSchemesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ColorFillTools.List;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListColorFillSchemesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListColorFillSchemesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ListColorFillSchemesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseListColorFillSchemesResult;

    /// <inheritdoc />
    protected override ListColorFillSchemesResult Execute(ToolCall<ListColorFillSchemesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        ListColorFillSchemesRequest request = toolCall.Request;

        List<ColorFillScheme> schemes = ColorFillSupport.Schemes(document);
        if (request.Category is { } category)
        {
            if (!Enum.TryParse(category.Trim(), ignoreCase: true, out BuiltInCategory parsed) || parsed == BuiltInCategory.INVALID)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'category'.", "Use OST_Rooms, OST_Areas, OST_MEPSpaces, OST_HVAC_Zones, OST_DuctCurves or OST_PipeCurves.");
            }

            schemes = [.. schemes.Where(s => (BuiltInCategory)RevitElements.ToInt64(s.CategoryId) == parsed)];
        }

        var applied = new List<long>();
        if (request.ViewId is { } viewId)
        {
            View view = ViewWriteHelpers.ResolveView(document, viewId, allowTemplates: true);
            foreach (ElementId categoryId in ColorFillSupport.Safe<ICollection<ElementId>>(() => view.SupportedColorFillCategoryIds(), []))
            {
                ElementId id = ColorFillSupport.Safe(() => view.GetColorFillSchemeId(categoryId), ElementId.InvalidElementId);
                if (id != ElementId.InvalidElementId)
                {
                    applied.Add(RevitElements.ToInt64(id));
                }
            }
        }

        Page<ColorFillSchemeInfo> page = Paginator.Paginate(schemes, window, scheme => ColorFillSupport.ToInfo(document, scheme, _text));
        return new ListColorFillSchemesResult(applied, page.Items, page.TotalCount, page.NextCursor);
    }
}

/// <summary>Handler for <c>manage_color_fill</c> (architecture, Write).</summary>
public sealed class ManageColorFillHandler : RevitWriteHandler<ManageColorFillRequest, ManageColorFillResult>
{
    private const int MaxEntries = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageColorFillHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ColorFillTools.Manage;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageColorFillRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageColorFillRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageColorFillResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageColorFillResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageColorFillRequest> context)
    {
        Document document = context.Document.Document;
        ManageColorFillRequest request = context.Request;
        switch (request.Operation)
        {
            case ColorFillOperations.Create:
                _ = PrepareCreate(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 color fill scheme.");
            case ColorFillOperations.Modify:
                _ = PrepareModify(document, request);
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Modify 1 color fill scheme.");
            case ColorFillOperations.Apply:
                _ = PrepareApply(document, request);
                return new WritePlan(request.LegendPoint is null ? 0 : 1, 1, 0, DeletedElementKinds.None, "Apply a color fill scheme to a view.");
            case ColorFillOperations.PlaceLegend:
                _ = PrepareLegend(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Place a color fill legend.");
            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'operation'.", "Use create, modify, apply or place_legend.");
        }
    }

    /// <inheritdoc />
    protected override ManageColorFillResult Apply(WriteContext<ManageColorFillRequest> context)
    {
        Document document = context.Document.Document;
        ManageColorFillRequest request = context.Request;
        return request.Operation switch
        {
            ColorFillOperations.Create => ApplyCreate(context, document, request),
            ColorFillOperations.Modify => ApplyModify(context, document, request),
            ColorFillOperations.Apply => ApplyToView(context, document, request),
            _ => ApplyLegend(context, document, request),
        };
    }

    private static (ColorFillScheme Source, string Name) PrepareCreate(Document document, ManageColorFillRequest request)
    {
        ColorFillScheme source = ColorFillSupport.Require(document, request.SchemeId);
        string name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0 || !source.IsValidSchemeName(name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' is empty, already used or has characters Revit refuses.", "Give a new unique name without { } [ ] | ; < > ? ` ~.");
        }

        return (source, name);
    }

    private static (ColorFillScheme Scheme, ElementId? Parameter, List<ColorFillEntryInput>? Entries) PrepareModify(Document document, ManageColorFillRequest request)
    {
        ColorFillScheme scheme = ColorFillSupport.Require(document, request.SchemeId);
        if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'title' is empty.", "Give the legend title text, or leave it out.");
        }

        if (request.Title is null && request.Parameter is null && request.ByRange is null && request.Entries is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "modify changes nothing.", "Pass 'title', 'parameter', 'byRange' or 'entries'.");
        }

        ElementId? parameter = request.Parameter is { } name ? ColorFillSupport.ResolveParameter(document, scheme, name) : null;
        if (request.Entries is { } entries && (entries.Count == 0 || entries.Count > MaxEntries))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'entries' must hold 1 to 200 entries.", "Pass the entries the scheme must hold.");
        }

        if (request.ByRange == true && request.Parameter is null && !scheme.CanDefineByRange())
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This scheme cannot colour by range.", "Only numeric parameters can be coloured by range.");
        }

        return (scheme, parameter, request.Entries?.ToList());
    }

    private static (View View, ColorFillScheme Scheme) PrepareApply(Document document, ManageColorFillRequest request)
    {
        ColorFillScheme scheme = ColorFillSupport.Require(document, request.SchemeId);
        View view = ViewWriteHelpers.ResolveView(document, request.ViewId ?? 0, allowTemplates: false);
        if (!view.SupportedColorFillCategoryIds().Contains(scheme.CategoryId))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This view cannot be coloured by this scheme.", "Use a plan, section or area plan view; a scheme of areas goes with an area plan of its area scheme.");
        }

        if (request.Remove != true && !view.CanApplyColorFillScheme(scheme.CategoryId, scheme.Id))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit does not accept this scheme in this view.", "For areas, use an area plan of the scheme's area scheme (list_color_fill_schemes 'areaSchemeId').");
        }

        if (request.LegendPoint is not null && request.Remove == true)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'legendPoint' and 'remove' cancel each other.", "Pass one of them.");
        }

        return (view, scheme);
    }

    private static (View View, ColorFillScheme Scheme) PrepareLegend(Document document, ManageColorFillRequest request)
    {
        (View view, ColorFillScheme scheme) = PrepareApply(document, request);
        if (view.GetColorFillSchemeId(scheme.CategoryId) != scheme.Id)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This scheme is not applied in the view: Revit draws the legend of the scheme in use.", "Apply it first with operation 'apply'.");
        }

        return (view, scheme);
    }

    private ManageColorFillResult ApplyCreate(WriteContext<ManageColorFillRequest> context, Document document, ManageColorFillRequest request)
    {
        (ColorFillScheme source, string name) = PrepareCreate(document, request);
        ColorFillScheme created = context.Transaction("BIMproxy: create color fill scheme", () =>
        {
            try
            {
                return (ColorFillScheme)document.GetElement(source.Duplicate(name));
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused this scheme name. " + RevitMessage.Of(ex), "Give a new unique name.", ex);
            }
        });
        context.RecordCreated(created);
        return new ManageColorFillResult(request.Operation, ColorFillSupport.ToInfo(document, created, _text), null, null);
    }

    private ManageColorFillResult ApplyModify(WriteContext<ManageColorFillRequest> context, Document document, ManageColorFillRequest request)
    {
        (ColorFillScheme scheme, ElementId? parameter, List<ColorFillEntryInput>? inputs) = PrepareModify(document, request);
        context.EnsureEditable(scheme);
        context.RecordUndoOperation(ColorFillSupport.Capture(scheme));
        string before = Describe(scheme);
        context.Transaction("BIMproxy: modify color fill scheme", () =>
        {
            try
            {
                if (request.Title is { } title)
                {
                    scheme.Title = title;
                }

                if (parameter is not null && scheme.ParameterDefinition != parameter)
                {
                    scheme.ParameterDefinition = parameter;
                }

                if (request.ByRange is { } byRange && scheme.IsByRange != byRange)
                {
                    scheme.IsByRange = byRange;
                }

                if (inputs is not null)
                {
                    SetEntries(document, scheme, inputs);
                }
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused this change to the scheme. " + RevitMessage.Of(ex), "Check the parameter, the mode and the values of the entries.", ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "This scheme cannot colour by range. " + RevitMessage.Of(ex), "Only numeric parameters can be coloured by range.", ex);
            }
        });
        context.RecordModified(scheme);
        context.RecordChange(
            scheme.Id,
            "colorFill",
            ParameterData.FromText(_text.Create(before, DataClass.Technical)),
            ParameterData.FromText(_text.Create(Describe(scheme), DataClass.Technical)));
        return new ManageColorFillResult(request.Operation, ColorFillSupport.ToInfo(document, scheme, _text), null, null);
    }

    private static string Describe(ColorFillScheme scheme) =>
        string.Format(CultureInfo.InvariantCulture, "{0} entries, {1}", scheme.GetEntries().Count, scheme.IsByRange ? "by range" : "by value");

    private static void SetEntries(Document document, ColorFillScheme scheme, List<ColorFillEntryInput> inputs)
    {
        IList<ColorFillSchemeEntry> current = scheme.GetEntries();
        var entries = new List<ColorFillSchemeEntry>(inputs.Count);
        for (int i = 0; i < inputs.Count; i++)
        {
            ColorFillSchemeEntry probe = ColorFillSupport.NewEntry(document, scheme, inputs[i], i, existing: null);
            ColorFillSchemeEntry? existing = ColorFillSupport.Match(current, probe);
            entries.Add(existing is null ? probe : ColorFillSupport.NewEntry(document, scheme, inputs[i], i, existing));
        }

        EntryAndSchemeConsistency consistency = scheme.AreEntriesConsistentWithScheme(entries);
        if (consistency != EntryAndSchemeConsistency.Consistent)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The entries do not suit the scheme: " + consistency + ".",
                "Check that values are distinct, of the scheme's storage type, and that the fill patterns are drafting patterns.");
        }

        scheme.SetEntries(entries);
    }

    private ManageColorFillResult ApplyToView(WriteContext<ManageColorFillRequest> context, Document document, ManageColorFillRequest request)
    {
        (View view, ColorFillScheme scheme) = PrepareApply(document, request);
        ElementId category = scheme.CategoryId;
        ViewGraphicsSupport.Record(
            context,
            view,
            ViewAppearanceSupport.ColorFillPrefix + RevitElements.ToInt64(category).ToString(CultureInfo.InvariantCulture),
            new JsonObject { ["scheme"] = RevitElements.ToInt64(view.GetColorFillSchemeId(category)) });
        ColorFillLegend? legend = null;
        context.Transaction("BIMproxy: apply color fill scheme", () =>
        {
            view.SetColorFillSchemeId(category, request.Remove == true ? ElementId.InvalidElementId : scheme.Id);
            if (request.LegendPoint is { } point)
            {
                legend = CreateLegend(document, view, category, point);
            }
        });
        context.RecordModified(view);
        if (legend is not null)
        {
            context.RecordCreated(legend);
        }

        return new ManageColorFillResult(request.Operation, ColorFillSupport.ToInfo(document, scheme, _text), RevitElements.ToRef(view), legend is null ? null : RevitElements.ToRef(legend));
    }

    private ManageColorFillResult ApplyLegend(WriteContext<ManageColorFillRequest> context, Document document, ManageColorFillRequest request)
    {
        (View view, ColorFillScheme scheme) = PrepareLegend(document, request);
        ColorFillLegend legend = context.Transaction("BIMproxy: place color fill legend", () => CreateLegend(document, view, scheme.CategoryId, request.LegendPoint));
        context.RecordCreated(legend);
        return new ManageColorFillResult(request.Operation, ColorFillSupport.ToInfo(document, scheme, _text), RevitElements.ToRef(view), RevitElements.ToRef(legend));
    }

    private static XYZ CropCentre(View view)
    {
        BoundingBoxXYZ box = view.CropBox;
        return box.Transform.OfPoint((box.Min + box.Max) / 2);
    }

    private static ColorFillLegend CreateLegend(Document document, View view, ElementId category, PlanPoint? point)
    {
        XYZ origin = point is { } p ? AnnotationSupport.ToViewPoint(document, view, p.X, p.Y) : CropCentre(view);

        // The origin must lie in the view plane: drop what is along the view direction.
        origin -= view.ViewDirection * (origin - view.Origin).DotProduct(view.ViewDirection);
        try
        {
            return ColorFillLegend.Create(document, view.Id, category, origin);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused to place the legend there. " + RevitMessage.Of(ex), "Check that the scheme is applied in the view and the point is in the view.", ex);
        }
    }
}
