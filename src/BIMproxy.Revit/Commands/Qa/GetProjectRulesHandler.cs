// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Core.Content;
using BIMproxy.Core.Rules;
using BIMproxy.Revit.Rules;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Qa;

/// <summary>Handler for <c>get_project_rules</c> (qa, Read).</summary>
public sealed class GetProjectRulesHandler : RevitToolHandler<GetProjectRulesRequest, ProjectRulesResult>
{
    private readonly ModelTextFactory _text;
    private readonly ProjectRulesProvider _rules;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="rules">Project rules provider.</param>
    public GetProjectRulesHandler(ToolHandlerServices services, ModelTextFactory text, ProjectRulesProvider rules)
        : base(services)
    {
        _text = text;
        _rules = rules;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetProjectRulesTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetProjectRulesRequest> RequestTypeInfo => ContractsJsonContext.Default.GetProjectRulesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ProjectRulesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseProjectRulesResult;

    /// <inheritdoc />
    protected override ProjectRulesResult Execute(ToolCall<GetProjectRulesRequest> toolCall)
    {
        ProjectRulesParseResult? result = _rules.Get(toolCall.Document.Document);
        if (result is null)
        {
            return new ProjectRulesResult(false, false, [], [], [], null);
        }

        if (result.Rules is not { } rules)
        {
            return new ProjectRulesResult(true, false, result.Errors.Select(Free).ToList(), [], [], null);
        }

        return new ProjectRulesResult(
            true,
            true,
            [],
            rules.Naming.Select(r => new NamingRuleInfo(
                r.Kind,
                r.Target,
                r.ViewType,
                r.Category is null ? null : Free(r.Category),
                Free(r.Pattern),
                r.Example is null ? null : Free(r.Example))).ToList(),
            rules.RequiredParameters.Select(r => new RequiredParametersInfo(Free(r.Category), r.Parameters.Select(Free).ToList())).ToList(),
            rules.Guidance is null ? null : Free(rules.Guidance));
    }

    private Contracts.Model.ModelText Free(string value) => _text.Create(value, DataClass.FreeText);
}
