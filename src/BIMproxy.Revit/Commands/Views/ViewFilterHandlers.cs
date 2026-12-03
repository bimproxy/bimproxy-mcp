// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Handler for <c>list_view_filters</c> (views, Read).</summary>
public sealed class ListViewFiltersHandler : RevitToolHandler<ListViewFiltersRequest, Page<ViewFilterInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListViewFiltersHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewGraphicsTools.ListViewFilters;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListViewFiltersRequest> RequestTypeInfo => ContractsJsonContext.Default.ListViewFiltersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<ViewFilterInfo>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponsePageViewFilterInfo;

    /// <inheritdoc />
    protected override Page<ViewFilterInfo> Execute(ToolCall<ListViewFiltersRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        View? view = toolCall.Request.ViewId is { } viewId ? ViewWriteHelpers.ResolveView(document, viewId, allowTemplates: true) : null;

        List<FilterElement> filters;
        if (view is not null)
        {
            // View.GetOrderedFilters: since Revit 2021.
            filters = view.GetOrderedFilters().Select(id => document.GetElement(id)).OfType<FilterElement>().ToList();
        }
        else
        {
            using var collector = new FilteredElementCollector(document);
            filters = collector.OfClass(typeof(FilterElement)).Cast<FilterElement>()
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => RevitElements.ToInt64(f.Id))
                .ToList();
        }

        return Paginator.Paginate(filters, window, filter => new ViewFilterInfo(
            RevitElements.ToRef(filter),
            _text.Create(filter.Name, DataClass.Technical),
            Categories(document, filter),
            filter is ParameterFilterElement,
            view is null ? null : new AppliedFilterState(view.GetFilterVisibility(filter.Id), view.GetIsFilterEnabled(filter.Id))));
    }

    private IReadOnlyList<CategoryRef> Categories(Document document, FilterElement filter)
    {
        if (filter is not ParameterFilterElement parameterFilter)
        {
            return [];
        }

        // ParameterFilterElement.GetCategories: since Revit 2014.
        return ViewGraphicsSupport.ToRefs(
            parameterFilter.GetCategories().Select(id => Category.GetCategory(document, id)).Where(c => c is not null),
            _text);
    }
}

/// <summary>Handler for <c>create_view_filter</c> (views, Write): a rule-based filter on categories.</summary>
public sealed class CreateViewFilterHandler : RevitWriteHandler<CreateViewFilterRequest, CreateViewFilterResult>
{
    private const int MaxRules = 10;
    private const int MaxNameLength = 100;
    private const int SampleElements = 500;

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;
    private readonly ParameterCatalog _parameters;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    /// <param name="parameters">Built-in parameter catalog.</param>
    public CreateViewFilterHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories, ParameterCatalog parameters)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewGraphicsTools.CreateViewFilter;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateViewFilterRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateViewFilterRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateViewFilterResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateViewFilterResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateViewFilterRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(
            1,
            0,
            0,
            DeletedElementKinds.None,
            string.Format(
                CultureInfo.InvariantCulture,
                "Create 1 view filter on {0} categories with {1} rules.",
                prepared.Categories.Count,
                prepared.Rules.Count));
    }

    /// <inheritdoc />
    protected override CreateViewFilterResult Apply(WriteContext<CreateViewFilterRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        List<ElementId> categoryIds = prepared.Categories.Select(c => c.Id).ToList();

        ParameterFilterElement filter = context.Transaction("BIMproxy: create view filter", () =>
        {
            // ParameterFilterElement.Create: since Revit 2019 (with an ElementFilter).
            if (prepared.Rules.Count == 0)
            {
                return ParameterFilterElement.Create(document, prepared.Name, categoryIds);
            }

            ElementFilter elementFilter = context.Request.MatchAny == true && prepared.Rules.Count > 1
                ? new LogicalOrFilter(prepared.Rules.Select(r => (ElementFilter)new ElementParameterFilter(r)).ToList())
                : new ElementParameterFilter(prepared.Rules.ToList());
            if (!ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(document, new HashSet<ElementId>(categoryIds), elementFilter))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused these rules for these categories.",
                    "Use parameters that every category has, and a value of the parameter's type.");
            }

            return ParameterFilterElement.Create(document, prepared.Name, categoryIds, elementFilter);
        });

        context.RecordCreated(filter);
        return new CreateViewFilterResult(
            RevitElements.ToRef(filter),
            _text.Create(filter.Name, DataClass.Technical),
            ViewGraphicsSupport.ToRefs(prepared.Categories, _text),
            prepared.Rules.Count);
    }

    private static string ValidateName(Document document, string? raw)
    {
        string name = raw?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' must have 1 to 100 characters.", "Pass a short filter name, for example 'Fire walls'.");
        }

        // NamingUtils.IsValidName: since Revit 2015.
        if (!NamingUtils.IsValidName(name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' contains characters prohibited by Revit.", "Remove \\ : { } [ ] | ; < > ? ` ~ and retry.");
        }

        // FilterElement.IsNameUnique: since Revit 2014.
        if (!FilterElement.IsNameUnique(document, name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A filter already has this name.", "Choose another name, or call list_view_filters and reuse the existing filter.");
        }

        return name;
    }

    private static FilterRule BuildRule(ElementId parameterId, StorageType storage, ForgeTypeId? spec, ViewFilterRule rule)
    {
        string op = rule.Operator;
        if (op == "hasValue")
        {
            return ParameterFilterRuleFactory.CreateHasValueParameterRule(parameterId);
        }

        if (op == "hasNoValue")
        {
            return ParameterFilterRuleFactory.CreateHasNoValueParameterRule(parameterId);
        }

        JsonElement value = rule.Value ?? throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "The rule on '" + rule.Parameter + "' needs a 'value'.",
            "Pass a string or a number in 'value'.");

        // ParameterFilterRuleFactory: string overloads without case sensitivity since Revit 2022, others since 2013.
        switch (storage)
        {
            case StorageType.String:
                string text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
                return op switch
                {
                    "equals" => ParameterFilterRuleFactory.CreateEqualsRule(parameterId, text),
                    "notEquals" => ParameterFilterRuleFactory.CreateNotEqualsRule(parameterId, text),
                    "contains" => ParameterFilterRuleFactory.CreateContainsRule(parameterId, text),
                    "notContains" => ParameterFilterRuleFactory.CreateNotContainsRule(parameterId, text),
                    "beginsWith" => ParameterFilterRuleFactory.CreateBeginsWithRule(parameterId, text),
                    "endsWith" => ParameterFilterRuleFactory.CreateEndsWithRule(parameterId, text),
                    "greaterThan" => ParameterFilterRuleFactory.CreateGreaterRule(parameterId, text),
                    "greaterOrEqual" => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(parameterId, text),
                    "lessThan" => ParameterFilterRuleFactory.CreateLessRule(parameterId, text),
                    "lessOrEqual" => ParameterFilterRuleFactory.CreateLessOrEqualRule(parameterId, text),
                    _ => throw UnknownOperator(),
                };

            case StorageType.Integer:
                int whole = value.ValueKind switch
                {
                    JsonValueKind.True => 1,
                    JsonValueKind.False => 0,
                    JsonValueKind.Number when value.TryGetInt32(out int n) => n,
                    _ => throw NumberExpected(rule),
                };
                return op switch
                {
                    "equals" => ParameterFilterRuleFactory.CreateEqualsRule(parameterId, whole),
                    "notEquals" => ParameterFilterRuleFactory.CreateNotEqualsRule(parameterId, whole),
                    "greaterThan" => ParameterFilterRuleFactory.CreateGreaterRule(parameterId, whole),
                    "greaterOrEqual" => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(parameterId, whole),
                    "lessThan" => ParameterFilterRuleFactory.CreateLessRule(parameterId, whole),
                    "lessOrEqual" => ParameterFilterRuleFactory.CreateLessOrEqualRule(parameterId, whole),
                    _ => throw TextOperatorOnNumber(rule),
                };

            case StorageType.Double:
                if (value.ValueKind != JsonValueKind.Number)
                {
                    throw NumberExpected(rule);
                }

                double number = ToInternal(spec, value.GetDouble());
                const double epsilon = 1e-4;
                return op switch
                {
                    "equals" => ParameterFilterRuleFactory.CreateEqualsRule(parameterId, number, epsilon),
                    "notEquals" => ParameterFilterRuleFactory.CreateNotEqualsRule(parameterId, number, epsilon),
                    "greaterThan" => ParameterFilterRuleFactory.CreateGreaterRule(parameterId, number, epsilon),
                    "greaterOrEqual" => ParameterFilterRuleFactory.CreateGreaterOrEqualRule(parameterId, number, epsilon),
                    "lessThan" => ParameterFilterRuleFactory.CreateLessRule(parameterId, number, epsilon),
                    "lessOrEqual" => ParameterFilterRuleFactory.CreateLessOrEqualRule(parameterId, number, epsilon),
                    _ => throw TextOperatorOnNumber(rule),
                };

            case StorageType.ElementId:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long id))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The parameter '" + rule.Parameter + "' refers to an element: pass its element id as a number.",
                        "For a level, pass its id from list_levels.");
                }

                return op switch
                {
                    "equals" => ParameterFilterRuleFactory.CreateEqualsRule(parameterId, new ElementId(id)),
                    "notEquals" => ParameterFilterRuleFactory.CreateNotEqualsRule(parameterId, new ElementId(id)),
                    _ => throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Only 'equals' and 'notEquals' work on a parameter that refers to an element.",
                        "Use equals or notEquals."),
                };

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "This parameter cannot be used in a filter rule.", "Choose another parameter.");
        }
    }

    private static double ToInternal(ForgeTypeId? spec, double value)
    {
        if (spec is null)
        {
            return value;
        }

        // UnitUtils.ConvertToInternalUnits(double, ForgeTypeId): since Revit 2021.
        if (spec == SpecTypeId.Length)
        {
            return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Meters);
        }

        if (spec == SpecTypeId.Area)
        {
            return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.SquareMeters);
        }

        if (spec == SpecTypeId.Volume)
        {
            return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.CubicMeters);
        }

        return spec == SpecTypeId.Angle ? UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Degrees) : value;
    }

    private static BimproxyException UnknownOperator() => new(
        ErrorCodes.InvalidArguments,
        "Unknown rule operator.",
        "Use equals, notEquals, greaterThan, greaterOrEqual, lessThan, lessOrEqual, contains, notContains, beginsWith, endsWith, hasValue or hasNoValue.");

    private static BimproxyException NumberExpected(ViewFilterRule rule) => new(
        ErrorCodes.InvalidArguments,
        "The parameter '" + rule.Parameter + "' is a number: 'value' must be a number.",
        "Pass a number (lengths in metres, areas in square metres; 1 or 0 for Yes/No).");

    private static BimproxyException TextOperatorOnNumber(ViewFilterRule rule) => new(
        ErrorCodes.InvalidArguments,
        "The parameter '" + rule.Parameter + "' is a number: text operators do not apply.",
        "Use equals, notEquals, greaterThan, greaterOrEqual, lessThan or lessOrEqual.");

    private static (StorageType Storage, ForgeTypeId? Spec) Describe(Document document, ElementId parameterId, IList<ElementId> categoryIds)
    {
        // A sample element of the categories gives the storage type and the spec (for unit conversion).
        using var collector = new FilteredElementCollector(document);
        foreach (Element element in collector.WherePasses(new ElementMulticategoryFilter(categoryIds)).Take(SampleElements))
        {
            Parameter? parameter = RevitElements.ToInt64(parameterId) < 0
                ? element.get_Parameter((BuiltInParameter)RevitElements.ToInt64(parameterId))
                : element.Parameters.Cast<Parameter>().FirstOrDefault(p => p.Id == parameterId);
            if (parameter?.Definition is { } definition)
            {
                // Definition.GetDataType: since Revit 2022.
                return (parameter.StorageType, definition.GetDataType());
            }
        }

        if (RevitElements.ToInt64(parameterId) < 0)
        {
            // ParameterUtils.GetParameterTypeId and Document.GetTypeOfStorage(ForgeTypeId): since Revit 2022.
            var builtIn = (BuiltInParameter)RevitElements.ToInt64(parameterId);
            return (document.GetTypeOfStorage(ParameterUtils.GetParameterTypeId(builtIn)), null);
        }

        if (document.GetElement(parameterId) is ParameterElement parameterElement)
        {
            ForgeTypeId spec = parameterElement.GetDefinition().GetDataType();

            // UnitUtils.IsMeasurableSpec: since Revit 2021.
            if (UnitUtils.IsMeasurableSpec(spec))
            {
                return (StorageType.Double, spec);
            }

            return spec == SpecTypeId.Int.Integer || spec == SpecTypeId.Boolean.YesNo ? (StorageType.Integer, spec) : (StorageType.String, spec);
        }

        return (StorageType.String, null);
    }

    private Prepared Prepare(Document document, CreateViewFilterRequest request)
    {
        string name = ValidateName(document, request.Name);
        if (request.Categories is null || request.Categories.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'categories' must have at least one category.", "Pass for example ['OST_Walls'].");
        }

        List<Category> categories = ViewGraphicsSupport.ResolveCategories(document, _categories, request.Categories, "categories");

        // ParameterFilterUtilities.GetAllFilterableCategories: since Revit 2014.
        ICollection<ElementId> filterable = ParameterFilterUtilities.GetAllFilterableCategories();
        Category? notFilterable = categories.FirstOrDefault(c => !filterable.Contains(c.Id));
        if (notFilterable is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A category cannot be used in a view filter.",
                "Remove it from 'categories'.",
                ErrorDetails.Technical(("category", notFilterable.BuiltInCategory.ToString())));
        }

        IReadOnlyList<ViewFilterRule> rules = request.Rules ?? [];
        if (rules.Count > MaxRules)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 10 rules.", "Reduce the number of rules.");
        }

        var built = new List<FilterRule>();
        if (rules.Count > 0)
        {
            List<ElementId> categoryIds = categories.Select(c => c.Id).ToList();

            // ParameterFilterUtilities.GetFilterableParametersInCommon: since Revit 2014.
            List<ElementId> available = ParameterFilterUtilities.GetFilterableParametersInCommon(document, categoryIds).ToList();
            foreach (ViewFilterRule rule in rules)
            {
                ElementId parameterId = FindParameter(document, available, rule.Parameter);
                (StorageType storage, ForgeTypeId? spec) = Describe(document, parameterId, categoryIds);
                try
                {
                    built.Add(BuildRule(parameterId, storage, spec, rule));
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused the rule on '" + rule.Parameter + "'.",
                        "Use a value of the parameter's type and an operator that applies to it.",
                        ex);
                }
            }
        }

        return new Prepared(name, categories, built);
    }

    private ElementId FindParameter(Document document, List<ElementId> available, string input)
    {
        string trimmed = input?.Trim() ?? string.Empty;
        if (_parameters.Resolve(trimmed) is ResolvedName<BuiltInParameter> resolved)
        {
            var builtInId = new ElementId(resolved.Entry.Key);
            if (available.Contains(builtInId))
            {
                return builtInId;
            }
        }

        foreach (ElementId id in available)
        {
            if (string.Equals(ParameterName(document, id), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }
        }

        string sample = string.Join(", ", available.Select(id => ParameterName(document, id)).Where(n => n.Length > 0).Distinct().OrderBy(n => n, StringComparer.Ordinal).Take(80));
        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "This parameter cannot filter every category of the filter.",
            "Use one of the parameters listed in 'details.available', or fewer categories.",
            ErrorDetails.Technical(("parameter", trimmed), ("available", sample)));
    }

    private string ParameterName(Document document, ElementId id)
    {
        long value = RevitElements.ToInt64(id);
        if (value < 0)
        {
            return _parameters.GetCurrentLabel((BuiltInParameter)value);
        }

        return document.GetElement(id) is ParameterElement parameter ? parameter.Name : string.Empty;
    }

    private sealed record Prepared(string Name, List<Category> Categories, List<FilterRule> Rules);
}

/// <summary>Handler for <c>apply_view_filter</c> (views, Write): adds, changes or removes a filter in a view.</summary>
public sealed class ApplyViewFilterHandler : RevitWriteHandler<ApplyViewFilterRequest, ApplyViewFilterResult>
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public ApplyViewFilterHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewGraphicsTools.ApplyViewFilter;

    /// <inheritdoc />
    protected override JsonTypeInfo<ApplyViewFilterRequest> RequestTypeInfo => ContractsJsonContext.Default.ApplyViewFilterRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ApplyViewFilterResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultApplyViewFilterResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ApplyViewFilterRequest> context)
    {
        (View view, FilterElement filter) = Resolve(context.Document.Document, context.Request);
        bool change = HasChange(view, filter, context.Request);
        return new WritePlan(
            0,
            change ? 1 : 0,
            0,
            DeletedElementKinds.None,
            !change
                ? "No change: the view already has this filter state."
                : context.Request.Remove == true ? "Remove 1 filter from 1 view." : "Apply 1 filter to 1 view.");
    }

    /// <inheritdoc />
    protected override ApplyViewFilterResult Apply(WriteContext<ApplyViewFilterRequest> context)
    {
        Document document = context.Document.Document;
        ApplyViewFilterRequest request = context.Request;
        (View view, FilterElement filter) = Resolve(document, request);
        if (HasChange(view, filter, request))
        {
            context.Transaction("BIMproxy: apply view filter", () =>
            {
                ViewGraphicsSupport.RecordFilter(context, view, filter.Id);
                try
                {
                    // View.AddFilter, RemoveFilter, SetFilterVisibility, SetFilterOverrides: since Revit 2014.
                    if (request.Remove == true)
                    {
                        view.RemoveFilter(filter.Id);
                        return;
                    }

                    if (!view.IsFilterApplied(filter.Id))
                    {
                        view.AddFilter(filter.Id);
                    }

                    if (request.Visible is { } visible)
                    {
                        view.SetFilterVisibility(filter.Id, visible);
                    }

                    if (request.Overrides is not null)
                    {
                        view.SetFilterOverrides(filter.Id, ViewGraphicsSupport.Merge(document, view.GetFilterOverrides(filter.Id), request.Overrides));
                    }
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused this filter in this view.",
                        "Check that the view type supports filters and that the filter's categories are shown in it.",
                        ex);
                }
            });

            context.RecordModified(view);
        }

        bool applied = view.IsFilterApplied(filter.Id);
        return new ApplyViewFilterResult(
            RevitElements.ToRef(view),
            RevitElements.ToRef(filter),
            applied,
            applied && view.GetFilterVisibility(filter.Id));
    }

    private static bool HasChange(View view, FilterElement filter, ApplyViewFilterRequest request)
    {
        bool applied = view.IsFilterApplied(filter.Id);
        if (request.Remove == true)
        {
            return applied;
        }

        return !applied
            || request.Overrides is not null
            || (request.Visible is { } visible && view.GetFilterVisibility(filter.Id) != visible);
    }

    private static (View View, FilterElement Filter) Resolve(Document document, ApplyViewFilterRequest request)
    {
        View view = ViewWriteHelpers.ResolveView(document, request.ViewId, allowTemplates: true);
        if ((request.FilterId > 0 ? document.GetElement(new ElementId(request.FilterId)) : null) is not FilterElement filter)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'filterId' is not a view filter of this model.",
                "Call list_view_filters, or create one with create_view_filter.");
        }

        // View.AreGraphicsOverridesAllowed: since Revit 2014.
        if (!view.AreGraphicsOverridesAllowed())
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This view does not accept filters.", "Use a plan, section, elevation or 3D view.");
        }

        ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, BuiltInParameter.VIS_GRAPHICS_FILTERS, "filters");
        if (request.Remove != true)
        {
            ViewGraphicsSupport.Validate(request.Overrides);
        }

        return (view, filter);
    }
}
