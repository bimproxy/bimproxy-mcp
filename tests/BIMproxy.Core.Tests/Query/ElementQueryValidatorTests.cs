// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Tests.Query;

public sealed class ElementQueryValidatorTests
{
    private static readonly BimproxyLimits Limits = BimproxyLimits.Default;

    [Fact]
    public void Empty_request_uses_safe_defaults_and_default_fields()
    {
        ValidatedElementQuery query = ElementQueryValidator.Validate(new QueryElementsRequest(), Limits);

        query.Page.AfterId.Should().BeNull();
        query.Page.Limit.Should().Be(Limits.DefaultPageSize);
        query.Categories.Should().BeEmpty();
        query.Classes.Should().BeEmpty();
        query.FamilyName.Should().BeNull();
        query.TypeName.Should().BeNull();
        query.LevelId.Should().BeNull();
        query.ViewId.Should().BeNull();
        query.BoundingBox.Should().BeNull();
        query.ParameterFilters.Should().BeEmpty();
        query.IncludeTypes.Should().BeFalse();

        query.Fields.IncludeName.Should().BeTrue();
        query.Fields.IncludeCategory.Should().BeTrue();
        query.Fields.IncludeType.Should().BeTrue();
        query.Fields.IncludeLevel.Should().BeTrue();
        query.Fields.IncludeBoundingBox.Should().BeFalse();
        query.Fields.IncludeLocation.Should().BeFalse();
        query.Fields.ParameterQueries.Should().BeEmpty();
    }

    [Fact]
    public void The_unique_id_is_opt_in_and_is_not_taken_for_a_parameter()
    {
        ElementQueryValidator.Validate(new QueryElementsRequest(), Limits).Fields.IncludeUniqueId.Should().BeFalse();

        ValidatedElementQuery query = ElementQueryValidator.Validate(new QueryElementsRequest { Fields = ["uniqueId", "name"] }, Limits);

        query.Fields.IncludeUniqueId.Should().BeTrue();
        query.Fields.IncludeName.Should().BeTrue();
        query.Fields.ParameterQueries.Should().BeEmpty();
    }

    [Fact]
    public void The_design_option_is_an_opt_in_field_and_a_positive_id_filter()
    {
        ValidatedElementQuery defaults = ElementQueryValidator.Validate(new QueryElementsRequest(), Limits);
        defaults.Fields.IncludeDesignOption.Should().BeFalse();
        defaults.DesignOptionId.Should().BeNull();

        ValidatedElementQuery query = ElementQueryValidator.Validate(new QueryElementsRequest { Fields = ["designOption"], DesignOptionId = 812 }, Limits);
        query.Fields.IncludeDesignOption.Should().BeTrue();
        query.Fields.ParameterQueries.Should().BeEmpty();
        query.DesignOptionId.Should().Be(812);

        Action bad = () => ElementQueryValidator.Validate(new QueryElementsRequest { DesignOptionId = -1 }, Limits);
        bad.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void The_workset_and_phase_filters_are_read_and_the_status_defaults_to_new()
    {
        ValidatedElementQuery none = ElementQueryValidator.Validate(new QueryElementsRequest(), Limits);
        none.WorksetId.Should().BeNull();
        none.PhaseId.Should().BeNull();
        none.PhaseStatus.Should().BeNull();

        ValidatedElementQuery query = ElementQueryValidator.Validate(new QueryElementsRequest { WorksetId = 3, PhaseId = 40 }, Limits);
        query.WorksetId.Should().Be(3);
        query.PhaseId.Should().Be(40);
        query.PhaseStatus.Should().Be("new");

        ElementQueryValidator.Validate(new QueryElementsRequest { PhaseId = 40, PhaseStatus = "Demolished" }, Limits).PhaseStatus.Should().Be("demolished");
    }

    [Theory]
    [InlineData(-1, null, null)]
    [InlineData(null, 40L, "past")]
    [InlineData(null, null, "new")]
    [InlineData(null, -5L, null)]
    public void Bad_workset_and_phase_filters_are_refused(int? workset, long? phase, string? status)
    {
        Action bad = () => ElementQueryValidator.Validate(new QueryElementsRequest { WorksetId = workset, PhaseId = phase, PhaseStatus = status }, Limits);

        bad.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Empty_fields_list_selects_no_optional_fields()
    {
        ValidatedElementQuery query = ElementQueryValidator.Validate(
            new QueryElementsRequest { Fields = [] },
            Limits);

        query.Fields.IncludeName.Should().BeFalse();
        query.Fields.IncludeCategory.Should().BeFalse();
        query.Fields.IncludeType.Should().BeFalse();
        query.Fields.IncludeLevel.Should().BeFalse();
        query.Fields.IncludeBoundingBox.Should().BeFalse();
        query.Fields.IncludeLocation.Should().BeFalse();
        query.Fields.ParameterQueries.Should().BeEmpty();
    }

    [Fact]
    public void Fields_separates_built_in_fields_and_parameter_queries_deduplicated()
    {
        ValidatedElementQuery query = ElementQueryValidator.Validate(
            new QueryElementsRequest
            {
                Fields = ["NAME", "boundingBox", "location", "WALL_BASE_OFFSET", "wall_base_offset", "ALL_MODEL_MARK"],
            },
            Limits);

        query.Fields.IncludeName.Should().BeTrue();
        query.Fields.IncludeCategory.Should().BeFalse();
        query.Fields.IncludeType.Should().BeFalse();
        query.Fields.IncludeLevel.Should().BeFalse();
        query.Fields.IncludeBoundingBox.Should().BeTrue();
        query.Fields.IncludeLocation.Should().BeTrue();
        query.Fields.ParameterQueries.Should().Equal("WALL_BASE_OFFSET", "ALL_MODEL_MARK");
    }

    [Fact]
    public void Classes_resolve_case_insensitively_and_reject_unknown_with_suggestions()
    {
        ValidatedElementQuery ok = ElementQueryValidator.Validate(
            new QueryElementsRequest { Classes = ["wall", "Room", "WALL"] },
            Limits);
        ok.Classes.Select(c => c.Name).Should().Equal("Wall", "Room");

        Action typo = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { Classes = ["Wal"] },
            Limits);
        BimproxyException ex = typo.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Details.Should().ContainKey("suggestions");
        ex.Details!["suggestions"].Value.Should().Contain("Wall");
    }

    [Fact]
    public void Type_class_without_include_types_is_rejected()
    {
        Action act = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { Classes = ["WallType"], IncludeTypes = false },
            Limits);

        act.Should().Throw<BimproxyException>()
            .Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        ValidatedElementQuery allowed = ElementQueryValidator.Validate(
            new QueryElementsRequest { Classes = ["WallType"], IncludeTypes = true },
            Limits);
        allowed.Classes.Should().ContainSingle(c => c.Name == "WallType" && c.IsElementTypeClass);
    }

    [Fact]
    public void View_id_combined_with_include_types_is_rejected()
    {
        Action act = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ViewId = 1001, IncludeTypes = true },
            Limits);

        act.Should().Throw<BimproxyException>()
            .Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Non_positive_level_or_view_id_is_rejected(long badId)
    {
        Action badLevel = () => ElementQueryValidator.Validate(new QueryElementsRequest { LevelId = badId }, Limits);
        badLevel.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action badView = () => ElementQueryValidator.Validate(new QueryElementsRequest { ViewId = badId }, Limits);
        badView.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Empty_categories_classes_or_whitespace_names_are_rejected()
    {
        Action emptyCategories = () => ElementQueryValidator.Validate(new QueryElementsRequest { Categories = [] }, Limits);
        emptyCategories.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action blankCategory = () => ElementQueryValidator.Validate(new QueryElementsRequest { Categories = ["  "] }, Limits);
        blankCategory.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action emptyClasses = () => ElementQueryValidator.Validate(new QueryElementsRequest { Classes = [] }, Limits);
        emptyClasses.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action blankFamily = () => ElementQueryValidator.Validate(new QueryElementsRequest { FamilyName = "   " }, Limits);
        blankFamily.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action blankType = () => ElementQueryValidator.Validate(new QueryElementsRequest { TypeName = "" }, Limits);
        blankType.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Bounding_box_validates_dimensions_ordering_finiteness_and_mode()
    {
        ValidatedElementQuery ok = ElementQueryValidator.Validate(
            new QueryElementsRequest
            {
                BoundingBox = new QueryBoundingBox { Min = [-1, 0, 0], Max = [6, 4, 3.5], Mode = "inside" },
            },
            Limits);
        ok.BoundingBox.Should().Be(new ValidatedBoundingBox(-1, 0, 0, 6, 4, 3.5, QueryBoundingBoxMode.Inside));

        ValidatedElementQuery defaultMode = ElementQueryValidator.Validate(
            new QueryElementsRequest
            {
                BoundingBox = new QueryBoundingBox { Min = [0, 0, 0], Max = [1, 1, 1] },
            },
            Limits);
        defaultMode.BoundingBox!.Mode.Should().Be(QueryBoundingBoxMode.Intersects);

        Action wrongLength = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { BoundingBox = new QueryBoundingBox { Min = [0, 0], Max = [1, 1, 1] } },
            Limits);
        wrongLength.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action inverted = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { BoundingBox = new QueryBoundingBox { Min = [5, 0, 0], Max = [1, 1, 1] } },
            Limits);
        inverted.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action nonFinite = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { BoundingBox = new QueryBoundingBox { Min = [double.NaN, 0, 0], Max = [1, 1, 1] } },
            Limits);
        nonFinite.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        Action badMode = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { BoundingBox = new QueryBoundingBox { Min = [0, 0, 0], Max = [1, 1, 1], Mode = "outside" } },
            Limits);
        badMode.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Parameter_filters_validate_operators_and_value_requirements()
    {
        ValidatedElementQuery ok = ElementQueryValidator.Validate(
            new QueryElementsRequest
            {
                ParameterFilters =
                [
                    new ParameterFilterSpec { Parameter = "WALL_BASE_OFFSET", Op = "gt", Value = Json("0.1") },
                    new ParameterFilterSpec { Parameter = "ALL_MODEL_MARK", Op = "startsWith", Value = Json("\"W-\"") },
                    new ParameterFilterSpec { Parameter = "ALL_MODEL_INSTANCE_COMMENTS", Op = "hasValue" },
                    new ParameterFilterSpec { Parameter = "WALL_STRUCTURAL_SIGNIFICANT", Op = "eq", Value = Json("true") },
                ],
            },
            Limits);
        ok.ParameterFilters.Should().HaveCount(4);
        ok.ParameterFilters[0].Op.Should().Be(QueryOperator.Gt);
        ok.ParameterFilters[0].Value.TryAsDouble(out double d).Should().BeTrue();
        d.Should().Be(0.1);
        ok.ParameterFilters[1].Op.Should().Be(QueryOperator.StartsWith);
        ok.ParameterFilters[2].Op.Should().Be(QueryOperator.HasValue);
        ok.ParameterFilters[2].Value.Kind.Should().Be(QueryFilterValueKind.None);
        ok.ParameterFilters[3].Value.TryAsInt32(out int flag).Should().BeTrue();
        flag.Should().Be(1);

        // Unknown op gives suggestions.
        Action unknownOp = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "ALL_MODEL_MARK", Op = "contain", Value = Json("\"x\"") }] },
            Limits);
        BimproxyException opEx = unknownOp.Should().Throw<BimproxyException>().Which;
        opEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        opEx.Details!["suggestions"].Value.Should().Contain("contains");

        // hasValue with a value -> rejected.
        Action hasValueWithArg = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "ALL_MODEL_MARK", Op = "hasValue", Value = Json("\"x\"") }] },
            Limits);
        hasValueWithArg.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // eq without value -> rejected.
        Action eqWithoutArg = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "ALL_MODEL_MARK", Op = "eq" }] },
            Limits);
        eqWithoutArg.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // contains with number -> rejected.
        Action containsWithNumber = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "ALL_MODEL_MARK", Op = "contains", Value = Json("42") }] },
            Limits);
        containsWithNumber.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // gt with boolean -> rejected.
        Action gtWithBool = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "WALL_STRUCTURAL_SIGNIFICANT", Op = "gt", Value = Json("true") }] },
            Limits);
        gtWithBool.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // Object value -> rejected.
        Action objectValue = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "WALL_BASE_CONSTRAINT", Op = "eq", Value = Json("{\"id\":311}") }] },
            Limits);
        objectValue.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void The_in_operator_takes_an_array_of_ids_and_nothing_else()
    {
        ValidatedElementQuery ok = ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "WALL_BASE_CONSTRAINT", Op = "in", Value = Json("[311, 312]") }] },
            Limits);
        ok.ParameterFilters[0].Op.Should().Be(QueryOperator.In);
        ok.ParameterFilters[0].Value.TryAsIdList(out IReadOnlyList<long> ids).Should().BeTrue();
        ids.Should().Equal(311, 312);

        foreach (string bad in new[] { "311", "[]", "[\"a\"]", "[1.5]" })
        {
            Action invalid = () => ElementQueryValidator.Validate(
                new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "WALL_BASE_CONSTRAINT", Op = "in", Value = Json(bad) }] },
                Limits);
            invalid.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        }

        Action arrayWithEq = () => ElementQueryValidator.Validate(
            new QueryElementsRequest { ParameterFilters = [new ParameterFilterSpec { Parameter = "WALL_BASE_CONSTRAINT", Op = "eq", Value = Json("[311]") }] },
            Limits);
        arrayWithEq.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    private static JsonElement Json(string literal)
    {
        using JsonDocument doc = JsonDocument.Parse(literal);
        return doc.RootElement.Clone();
    }
}
