// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Detail components and annotation symbols in <c>place_instance</c>: which family goes in which view, with which arguments.</summary>
public sealed class ViewInstanceRulesTests
{
    private const string Detail = "OST_DetailComponents";
    private const string Annotation = "OST_GenericAnnotation";

    [Theory]
    [InlineData("OneLevelBased", "OST_Furniture", false, true, ViewInstanceKind.Model)]
    [InlineData("WorkPlaneBased", "OST_LightingFixtures", false, true, ViewInstanceKind.Model)]
    [InlineData("ViewBased", Detail, true, false, ViewInstanceKind.Point)]
    [InlineData("ViewBased", Annotation, true, false, ViewInstanceKind.Point)]
    [InlineData("CurveBasedDetail", Detail, true, false, ViewInstanceKind.Line)]
    public void The_placement_type_decides_how_the_instance_is_placed(string placement, string category, bool view, bool level, ViewInstanceKind expected)
    {
        bool end = expected == ViewInstanceKind.Line;

        ViewInstanceRules.Check(placement, category, view, level, hasHostOrFace: false, end, offset: 0, rotation: 0).Should().Be(expected);
    }

    [Theory]
    [InlineData("OneLevelBased", "OST_Furniture", true, true, false, false, 0, 0, "applies to detail components")]
    [InlineData("OneLevelBased", "OST_Furniture", false, true, false, true, 0, 0, "line-based detail components only")]
    [InlineData("OneLevelBased", "OST_Furniture", false, false, false, false, 0, 0, "'levelId' is required")]
    [InlineData("ViewBased", Detail, false, true, false, false, 0, 0, "placed in a view")]
    [InlineData("ViewBased", Detail, true, true, false, false, 0, 0, "do not apply with 'viewId'")]
    [InlineData("ViewBased", Annotation, true, false, true, false, 0, 0, "do not apply with 'viewId'")]
    [InlineData("ViewBased", Detail, true, false, false, false, 0.5, 0, "do not apply with 'viewId'")]
    [InlineData("ViewBased", Detail, true, false, false, true, 0, 0, "line-based detail components only")]
    [InlineData("ViewBased", "OST_DoorTags", true, false, false, false, 0, 0, "is a tag")]
    [InlineData("ViewBased", "OST_TitleBlocks", true, false, false, false, 0, 0, "Only detail components")]
    [InlineData("CurveBasedDetail", Detail, true, false, false, false, 0, 0, "needs 'end'")]
    [InlineData("CurveBasedDetail", Detail, true, false, false, true, 0, 45, "'rotationDegrees' does not apply")]
    public void Arguments_that_do_not_fit_the_family_are_refused(string placement, string category, bool view, bool level, bool host, bool end, double offset, double rotation, string expected)
    {
        BimproxyException error = FluentActions.Invoking(() => ViewInstanceRules.Check(placement, category, view, level, host, end, offset, rotation))
            .Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be("invalid_arguments");
        error.Message.Should().Contain(expected);
    }

    [Theory]
    [InlineData("FloorPlan", Detail)]
    [InlineData("CeilingPlan", Detail)]
    [InlineData("Section", Detail)]
    [InlineData("Elevation", Annotation)]
    [InlineData("Detail", Detail)]
    [InlineData("DraftingView", Detail)]
    [InlineData("Legend", Annotation)]
    [InlineData("DrawingSheet", Annotation)]
    public void Two_dimensional_views_take_the_instance(string viewType, string category)
    {
        FluentActions.Invoking(() => ViewInstanceRules.CheckView(viewType, isTemplate: false, category)).Should().NotThrow();
    }

    [Theory]
    [InlineData("ThreeD", Detail, false, "3D view")]
    [InlineData("ThreeD", Annotation, false, "3D view")]
    [InlineData("Schedule", Annotation, false, "schedule")]
    [InlineData("PanelSchedule", Detail, false, "schedule")]
    [InlineData("DrawingSheet", Detail, false, "not on sheets")]
    [InlineData("Walkthrough", Detail, false, "This view takes no")]
    [InlineData("FloorPlan", Detail, true, "view template")]
    public void Views_that_cannot_take_the_instance_are_refused(string viewType, string category, bool template, string expected)
    {
        BimproxyException error = FluentActions.Invoking(() => ViewInstanceRules.CheckView(viewType, template, category))
            .Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be("invalid_arguments");
        error.Message.Should().Contain(expected);
    }

    [Fact]
    public void Only_annotations_are_pointed_to_sheets()
    {
        BimproxyException detail = FluentActions.Invoking(() => ViewInstanceRules.CheckView("ThreeD", false, Detail)).Should().Throw<BimproxyException>().Which;
        BimproxyException annotation = FluentActions.Invoking(() => ViewInstanceRules.CheckView("ThreeD", false, Annotation)).Should().Throw<BimproxyException>().Which;

        detail.Hint.Should().NotContain("sheet");
        annotation.Hint.Should().Contain("sheet");
    }
}
