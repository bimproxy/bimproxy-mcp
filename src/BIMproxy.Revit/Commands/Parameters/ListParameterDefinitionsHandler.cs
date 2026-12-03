// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Parameters;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Parameters;

/// <summary>Handler for <c>list_parameter_definitions</c> (parameters, Read): project, shared and global parameters.</summary>
public sealed class ListParameterDefinitionsHandler : RevitToolHandler<ListParameterDefinitionsRequest, Page<ParameterDefinitionInfo>>
{
    private const string Project = "project";
    private const string Global = "global";

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListParameterDefinitionsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ParameterDefinitionTools.List;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListParameterDefinitionsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListParameterDefinitionsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<ParameterDefinitionInfo>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponsePageParameterDefinitionInfo;

    /// <inheritdoc />
    protected override Page<ParameterDefinitionInfo> Execute(ToolCall<ListParameterDefinitionsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        string? kind = toolCall.Request.Kind?.Trim().ToLowerInvariant();
        if (kind is not null && kind is not (Project or Global))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'kind' is not supported.", "Use 'project' or 'global', or omit it.");
        }

        // An alias written by the AI in the name filter stands for the real text of this project.
        ListParameterDefinitionsRequest request = AliasRehydrator.Rehydrate(toolCall.Request, RequestTypeInfo, toolCall.Egress);
        string? filter = string.IsNullOrWhiteSpace(request.NameContains) ? null : request.NameContains!.Trim();
        var rows = new List<Row>();

        if (kind is null or Project)
        {
            foreach (ProjectBinding binding in ParameterDefinitionSupport.ReadBindings(document))
            {
                if (filter is null || ParameterDefinitionRules.NameMatches(binding.Definition.Name, filter))
                {
                    rows.Add(new Row(Project, binding.Definition.Name, binding, null));
                }
            }
        }

        if (kind is null or Global)
        {
            // GlobalParametersManager.GetAllGlobalParameters: since Revit 2016.
            foreach (ElementId id in GlobalParametersManager.GetAllGlobalParameters(document))
            {
                if (document.GetElement(id) is GlobalParameter parameter
                    && (filter is null || ParameterDefinitionRules.NameMatches(parameter.Name, filter)))
                {
                    rows.Add(new Row(Global, parameter.Name, null, parameter));
                }
            }
        }

        List<Row> ordered = rows
            .OrderBy(r => r.Kind, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Paginator.Paginate(ordered, window, Describe);
    }

    private ParameterDefinitionInfo Describe(Row row)
    {
        if (row.Binding is { } binding)
        {
            ElementRef reference = binding.Element is null ? new ElementRef(RevitElements.ToInt64(binding.Definition.Id), string.Empty) : RevitElements.ToRef(binding.Element);

            // Definition.GetDataType: since Revit 2022. InternalDefinition.GetGroupTypeId: since Revit 2022.
            return new ParameterDefinitionInfo(
                Project,
                reference,
                _text.Create(binding.Definition.Name, DataClass.Technical),
                ParameterDefinitionSupport.DataTypeName(binding.Definition.GetDataType()),
                ParameterDefinitionSupport.GroupName(binding.Definition.GetGroupTypeId()),
                binding.IsInstance ? "instance" : "type",
                binding.SharedGuid is not null,
                binding.SharedGuid?.ToString("D"),
                ParameterDefinitionSupport.CategoriesOf(binding.Binding).Select(c => CategoryCatalog.ToRef(c, _text)).ToList(),
                null,
                null);
        }

        GlobalParameter global = row.Global!;
        ForgeTypeId dataType = global.GetDefinition().GetDataType();
        string? value = ParameterDefinitionSupport.DisplayValue(global.GetValue(), dataType);
        string? formula = global.GetFormula();
        bool isText = ParameterDefinitionSupport.DataTypeName(dataType) == "text";
        return new ParameterDefinitionInfo(
            Global,
            RevitElements.ToRef(global),
            _text.Create(global.Name, DataClass.Technical),
            ParameterDefinitionSupport.DataTypeName(dataType),
            null,
            null,
            null,
            null,
            null,
            value is null ? null : _text.Create(value, isText ? DataClass.FreeText : DataClass.Technical),
            string.IsNullOrEmpty(formula) ? null : _text.Create(formula, DataClass.Technical));
    }

    private sealed record Row(string Kind, string Name, ProjectBinding? Binding, GlobalParameter? Global);
}
