// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary><c>query_elements</c> text filters against hidden values (ADR 0016).</summary>
public sealed class QueryTextOracleTests
{
    // query_elements at Strict: part and text-order filters are refused, numeric order is not.
    [Theory]
    [InlineData(QueryOperators.Lt)]
    [InlineData(QueryOperators.Le)]
    [InlineData(QueryOperators.Gt)]
    [InlineData(QueryOperators.Ge)]
    public void Text_order_filters_are_refused_in_strict(string op)
    {
        QueryElementsRequest request = new()
        {
            ParameterFilters = [new ParameterFilterSpec { Parameter = "Comments", Op = op, Value = JsonSerializer.SerializeToElement("M") }],
        };

        Action act = () => QueryAliasRehydrator.EnsureNoMaskedTextOracle(request, PrivacyLevel.Strict);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Protected, new AliasTable()).Should().BeSameAs(request);
        QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Open, new AliasTable()).Should().BeSameAs(request);
    }

    [Theory]
    [InlineData(QueryOperators.Lt)]
    [InlineData(QueryOperators.Ge)]
    public void Numeric_order_filters_stay_allowed_in_strict(string op)
    {
        QueryElementsRequest request = new()
        {
            ParameterFilters = [new ParameterFilterSpec { Parameter = "Width", Op = op, Value = JsonSerializer.SerializeToElement(1.5) }],
        };

        QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Strict, new AliasTable()).Should().BeSameAs(request);
    }

    // At Protected the executor compares the aliased texts, only when something is hidden.
    [Fact]
    public void Known_values_switch_on_the_aliased_comparison_except_in_open()
    {
        var table = new AliasTable();
        TextOracleGuard.HasKnownValues(new EgressFilter(PrivacyLevel.Protected, table)).Should().BeFalse();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        TextOracleGuard.HasKnownValues(new EgressFilter(PrivacyLevel.Protected, table)).Should().BeTrue();
        TextOracleGuard.HasKnownValues(new EgressFilter(PrivacyLevel.Open, table)).Should().BeFalse();

        // "nary To" is inside the hidden value: it is not in the text the AI sees.
        var egress = new EgressFilter(PrivacyLevel.Protected, table);
        string shown = TextOracleGuard.VisibleText(egress, "L01 Canary Tower");
        ParameterFilterEvaluator.EvaluateString(shown, QueryOperator.Contains, TextOracleGuard.VisibleText(egress, "nary To")).Should().BeFalse();
        ParameterFilterEvaluator.EvaluateString(shown, QueryOperator.Contains, TextOracleGuard.VisibleText(egress, "Canary Tower")).Should().BeTrue();
        ParameterFilterEvaluator.EvaluateString(shown, QueryOperator.Lt, TextOracleGuard.VisibleText(egress, "L01 Canary U")).Should().BeFalse();
    }
}
