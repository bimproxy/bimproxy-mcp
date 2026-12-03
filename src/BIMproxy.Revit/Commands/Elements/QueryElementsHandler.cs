// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using BIMproxy.Revit.Privacy;
using BIMproxy.Revit.Query;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// <c>query_elements</c>: queries Revit elements with typed filters (categories, classes, family, type, level, view,
/// bounding box, parameter filters), selective field projection, keyset pagination, and a 2-second main-thread budget.
/// </summary>
public sealed class QueryElementsHandler : RevitToolHandler<QueryElementsRequest, QueryElementsResult>
{
    private readonly BimproxyLimits _limits;
    private readonly ElementQueryExecutor _executor;
    private readonly IAliasTableProvider _aliases;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="limits">Configured limits.</param>
    /// <param name="executor">Revit query executor.</param>
    /// <param name="aliases">Per-project alias tables, to read the real values behind aliases in text criteria.</param>
    public QueryElementsHandler(
        ToolHandlerServices services,
        BimproxyLimits limits,
        ElementQueryExecutor executor,
        IAliasTableProvider aliases)
        : base(services)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _aliases = aliases ?? throw new ArgumentNullException(nameof(aliases));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => QueryElementsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<QueryElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.QueryElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<QueryElementsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseQueryElementsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override QueryElementsResult Execute(ToolCall<QueryElementsRequest> toolCall)
    {
        // Aliases written by the AI in text criteria stand for real values of this project (never sent back).
        QueryElementsRequest request = QueryAliasRehydrator.Rehydrate(
            toolCall.Request,
            toolCall.Egress.Level,
            _aliases.GetTable(SensitiveValueHarvester.ProjectKeyOf(toolCall.Document.Document)));
        ValidatedElementQuery query = ElementQueryValidator.Validate(request, _limits);
        ElementQueryExecutionResult outcome = _executor.Execute(
            toolCall.Document.Document,
            query,
            toolCall.CancellationToken,
            Services.Versions.GetToken(toolCall.Document).ToString());

        if (outcome.PartialScan)
        {
            toolCall.Warn(
                QueryElementsTool.PartialScanWarningCode,
                "The 2-second main-thread scan budget was reached before scanning all candidates. Follow 'nextCursor' to continue.");
        }

        return outcome.Result;
    }
}
