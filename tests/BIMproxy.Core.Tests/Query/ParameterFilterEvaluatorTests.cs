// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Tests.Query;

public sealed class ParameterFilterEvaluatorTests
{
    [Theory]
    [InlineData("BIMproxy Wall 2 note", QueryOperator.Eq, "bimproxy wall 2 note", true)]
    [InlineData("BIMproxy Wall 2 note", QueryOperator.Eq, "BIMproxy Wall 1 note", false)]
    [InlineData("BIMproxy Wall 2 note", QueryOperator.Ne, "BIMproxy Wall 1 note", true)]
    [InlineData("BIMproxy Wall 2 note", QueryOperator.Ne, "bimproxy wall 2 note", false)]
    [InlineData("BIMproxy Wall 2 note", QueryOperator.Contains, "wall 2", true)]
    [InlineData("BIMproxy Wall 2 note", QueryOperator.Contains, "wall 9", false)]
    [InlineData("W-01", QueryOperator.StartsWith, "w-", true)]
    [InlineData("W-01", QueryOperator.StartsWith, "01", false)]
    [InlineData("W-01", QueryOperator.Lt, "W-02", true)]
    [InlineData("W-02", QueryOperator.Le, "W-02", true)]
    [InlineData("W-03", QueryOperator.Gt, "W-02", true)]
    [InlineData("W-02", QueryOperator.Ge, "W-02", true)]
    [InlineData(null, QueryOperator.Eq, "", false)]
    [InlineData(null, QueryOperator.Ne, "abc", false)]
    [InlineData("non-empty", QueryOperator.HasValue, "", true)]
    [InlineData("", QueryOperator.HasValue, "", false)]
    [InlineData(null, QueryOperator.HasValue, "", false)]
    [InlineData("", QueryOperator.HasNoValue, "", true)]
    [InlineData(null, QueryOperator.HasNoValue, "", true)]
    [InlineData("abc", QueryOperator.HasNoValue, "", false)]
    public void String_operator_semantics_are_case_insensitive_and_consistent(string? actual, QueryOperator op, string expected, bool match)
    {
        ParameterFilterEvaluator.EvaluateString(actual, op, expected).Should().Be(match);
    }

    [Theory]
    [InlineData(10, QueryOperator.Eq, 10, true)]
    [InlineData(10, QueryOperator.Eq, 11, false)]
    [InlineData(10, QueryOperator.Ne, 11, true)]
    [InlineData(10, QueryOperator.Lt, 11, true)]
    [InlineData(10, QueryOperator.Lt, 10, false)]
    [InlineData(10, QueryOperator.Le, 10, true)]
    [InlineData(10, QueryOperator.Gt, 9, true)]
    [InlineData(10, QueryOperator.Gt, 10, false)]
    [InlineData(10, QueryOperator.Ge, 10, true)]
    [InlineData(null, QueryOperator.Eq, 0, false)]
    [InlineData(null, QueryOperator.HasNoValue, 0, true)]
    [InlineData(0, QueryOperator.HasValue, 0, true)]
    public void Integer_operator_semantics_work_for_all_numeric_ops(int? actual, QueryOperator op, int expected, bool match)
    {
        ParameterFilterEvaluator.EvaluateInteger(actual, op, expected).Should().Be(match);
    }

    [Theory]
    [InlineData(0.25, QueryOperator.Eq, 0.25, true)]
    [InlineData(0.25 + 5e-10, QueryOperator.Eq, 0.25, true)]
    [InlineData(0.25 + 2e-9, QueryOperator.Eq, 0.25, false)]
    [InlineData(0.25 + 5e-10, QueryOperator.Ne, 0.25, false)]
    [InlineData(0.25 + 2e-9, QueryOperator.Ne, 0.25, true)]
    [InlineData(0.25 + 5e-10, QueryOperator.Gt, 0.25, false)]
    [InlineData(0.25 + 2e-9, QueryOperator.Gt, 0.25, true)]
    [InlineData(0.25 - 5e-10, QueryOperator.Ge, 0.25, true)]
    [InlineData(0.25 - 2e-9, QueryOperator.Ge, 0.25, false)]
    [InlineData(0.25 - 5e-10, QueryOperator.Lt, 0.25, false)]
    [InlineData(0.25 - 2e-9, QueryOperator.Lt, 0.25, true)]
    [InlineData(0.25 + 5e-10, QueryOperator.Le, 0.25, true)]
    [InlineData(0.25 + 2e-9, QueryOperator.Le, 0.25, false)]
    [InlineData(0.0, QueryOperator.Gt, 0.0, false)]
    [InlineData(0.15, QueryOperator.Gt, 0.0, true)]
    [InlineData(null, QueryOperator.Eq, 0.0, false)]
    [InlineData(double.NaN, QueryOperator.Eq, 0.0, false)]
    [InlineData(0.0, QueryOperator.HasValue, 0.0, true)]
    [InlineData(null, QueryOperator.HasNoValue, 0.0, true)]
    public void Double_operator_semantics_respect_one_nanometre_tolerance(double? actual, QueryOperator op, double expected, bool match)
    {
        ParameterFilterEvaluator.EvaluateDouble(actual, op, expected).Should().Be(match);
    }

    [Theory]
    [InlineData(311L, QueryOperator.Eq, 311L, true)]
    [InlineData(311L, QueryOperator.Eq, 312L, false)]
    [InlineData(311L, QueryOperator.Ne, 312L, true)]
    [InlineData(311L, QueryOperator.HasValue, 0L, true)]
    [InlineData(-1L, QueryOperator.HasValue, 0L, false)]
    [InlineData(-1L, QueryOperator.HasNoValue, 0L, true)]
    [InlineData(null, QueryOperator.HasNoValue, 0L, true)]
    public void Element_id_operator_semantics_treat_minus_one_as_no_value(long? actual, QueryOperator op, long expected, bool match)
    {
        ParameterFilterEvaluator.EvaluateElementId(actual, op, expected).Should().Be(match);
    }

    [Fact]
    public void Missing_parameter_on_element_matches_neither_has_value_nor_has_no_value()
    {
        ParameterFilterEvaluator.EvaluatePresence(QueryOperator.HasValue, parameterExists: false, hasEffectiveValue: false).Should().BeFalse();
        ParameterFilterEvaluator.EvaluatePresence(QueryOperator.HasNoValue, parameterExists: false, hasEffectiveValue: false).Should().BeFalse();
    }

    [Fact]
    public void Storage_type_validation_rejects_mismatched_operators_and_value_types()
    {
        // String param with numeric value -> invalid.
        Action strNum = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("ALL_MODEL_MARK", QueryOperator.Eq, QueryFilterValue.FromWholeNumber(5)),
            ParameterStorageKind.Text);
        strNum.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // Double param with string value -> invalid.
        Action dblStr = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("WALL_BASE_OFFSET", QueryOperator.Gt, QueryFilterValue.FromText("0.25")),
            ParameterStorageKind.RealNumber);
        dblStr.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // Double param with contains -> invalid.
        Action dblContains = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("WALL_BASE_OFFSET", QueryOperator.Contains, QueryFilterValue.FromText("0")),
            ParameterStorageKind.RealNumber);
        dblContains.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // Integer param with real number -> invalid.
        Action intReal = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("WALL_STRUCTURAL_SIGNIFICANT", QueryOperator.Eq, QueryFilterValue.FromRealNumber(1.5)),
            ParameterStorageKind.WholeNumber);
        intReal.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // Integer param with boolean -> valid (Yes/No).
        Action intBool = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("WALL_STRUCTURAL_SIGNIFICANT", QueryOperator.Eq, QueryFilterValue.FromBoolean(true)),
            ParameterStorageKind.WholeNumber);
        intBool.Should().NotThrow();

        // ElementId param with gt -> invalid.
        Action eidGt = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("WALL_BASE_CONSTRAINT", QueryOperator.Gt, QueryFilterValue.FromWholeNumber(300)),
            ParameterStorageKind.ElementId);
        eidGt.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // None storage type with eq -> invalid, with hasNoValue -> valid.
        Action noneEq = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("P", QueryOperator.Eq, QueryFilterValue.FromText("x")),
            ParameterStorageKind.None);
        noneEq.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action noneHasNoValue = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("P", QueryOperator.HasNoValue, QueryFilterValue.None),
            ParameterStorageKind.None);
        noneHasNoValue.Should().NotThrow();
    }

    [Fact]
    public void The_in_operator_matches_a_list_of_ids_on_element_id_parameters_only()
    {
        long[] ids = [311, 312];
        ParameterFilterEvaluator.EvaluateElementId(312, QueryOperator.In, 0, ids).Should().BeTrue();
        ParameterFilterEvaluator.EvaluateElementId(313, QueryOperator.In, 0, ids).Should().BeFalse();
        ParameterFilterEvaluator.EvaluateElementId(null, QueryOperator.In, 0, ids).Should().BeFalse();

        var filter = new ValidatedParameterFilter("WALL_BASE_CONSTRAINT", QueryOperator.In, QueryFilterValue.FromIdList(ids));
        Action onIds = () => ParameterFilterEvaluator.ValidateForStorageType(filter, ParameterStorageKind.ElementId);
        onIds.Should().NotThrow();
        foreach (ParameterStorageKind kind in new[] { ParameterStorageKind.Text, ParameterStorageKind.WholeNumber, ParameterStorageKind.RealNumber })
        {
            Action other = () => ParameterFilterEvaluator.ValidateForStorageType(filter, kind);
            other.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        }

        Action ordering = () => ParameterFilterEvaluator.ValidateForStorageType(
            new ValidatedParameterFilter("WALL_BASE_CONSTRAINT", QueryOperator.Lt, QueryFilterValue.FromWholeNumber(1)),
            ParameterStorageKind.ElementId);
        ordering.Should().Throw<BimproxyException>().Which.Hint.Should().Contain("'in'");
    }
}
