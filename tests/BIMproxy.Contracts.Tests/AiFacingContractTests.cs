// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Linq;
using System.Reflection;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Contracts.Tools.Vision;

namespace BIMproxy.Contracts.Tests;

/// <summary>What the AI sees: hints, bounds, wording and error codes of the tool contracts.</summary>
public sealed class AiFacingContractTests
{
    [Theory]
    [InlineData("manage_types")]
    [InlineData("manage_materials")]
    [InlineData("manage_view_sets")]
    [InlineData("manage_view_templates")]
    [InlineData("manage_links")]
    [InlineData("manage_line_styles")]
    [InlineData("manage_shared_parameters")]
    [InlineData("manage_global_parameters")]
    [InlineData("manage_project_parameters")]
    public void A_multi_action_tool_that_can_delete_is_annotated_destructive(string name)
    {
        ToolDescriptor descriptor = ToolCatalog.All.Single(d => d.Name == name);

        descriptor.Annotations.Destructive.Should().BeTrue("one of its operations deletes data");
        descriptor.Annotations.ReadOnly.Should().BeFalse();
    }

    [Fact]
    public void Every_error_code_has_a_description_for_the_generated_reference()
    {
        FieldInfo[] codes = typeof(ErrorCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).ToArray();

        codes.Should().NotBeEmpty();
        foreach (FieldInfo code in codes)
        {
            code.GetCustomAttribute<DescriptionAttribute>()?.Description.Should().NotBeNullOrWhiteSpace(code.Name);
        }
    }

    [Fact]
    public void The_list_page_size_is_bounded_in_the_base_request()
    {
        ValueRangeAttribute? range = typeof(PagedDocumentRequest).GetProperty(nameof(PagedDocumentRequest.Limit))!.GetCustomAttribute<ValueRangeAttribute>();

        range.Should().NotBeNull();
        range!.Minimum.Should().Be(1);
        range.Maximum.Should().Be(500);
    }

    [Fact]
    public void The_kind_filters_of_categories_and_links_list_their_values()
    {
        AllowedStringValuesAttribute categories = typeof(BIMproxy.Contracts.Tools.Categories.ListCategoriesRequest).GetProperty("Kind")!.GetCustomAttribute<AllowedStringValuesAttribute>()!;
        AllowedStringValuesAttribute links = typeof(BIMproxy.Contracts.Tools.Links.ListLinksRequest).GetProperty("Kind")!.GetCustomAttribute<AllowedStringValuesAttribute>()!;

        categories.Values.Should().BeEquivalentTo("model", "annotation", "analytical", "internal");
        links.Values.Should().BeEquivalentTo("revit", "cad", "image", "pointCloud");
    }

    [Fact]
    public void The_id_lists_of_the_core_write_tools_are_bounded()
    {
        ItemCountAttribute modify = typeof(BIMproxy.Contracts.Tools.Elements.ModifyElementsRequest).GetProperty("Ids")!.GetCustomAttribute<ItemCountAttribute>()!;
        ItemCountAttribute delete = typeof(BIMproxy.Contracts.Tools.Elements.DeleteElementsRequest).GetProperty("Ids")!.GetCustomAttribute<ItemCountAttribute>()!;

        (modify.Minimum, modify.Maximum).Should().Be((1, 500));
        (delete.Minimum, delete.Maximum).Should().Be((1, 500));
    }

    [Fact]
    public void Every_item_count_and_value_range_is_a_valid_interval()
    {
        var properties = typeof(ToolCatalog).Assembly.GetTypes()
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .ToList();

        foreach (PropertyInfo property in properties)
        {
            ItemCountAttribute? items = property.GetCustomAttribute<ItemCountAttribute>();
            if (items is not null)
            {
                items.Minimum.Should().BeLessThanOrEqualTo(items.Maximum, property.DeclaringType!.Name + "." + property.Name);
                items.Minimum.Should().BeGreaterThanOrEqualTo(0);
            }

            ValueRangeAttribute? range = property.GetCustomAttribute<ValueRangeAttribute>();
            if (range is not null)
            {
                range.Minimum.Should().BeLessThan(range.Maximum, property.DeclaringType!.Name + "." + property.Name);
            }
        }
    }

    [Theory]
    [InlineData("create_section")]
    [InlineData("create_3d_view_with_section_box")]
    public void The_vision_tools_that_can_keep_a_view_say_what_stays_in_the_model(string name)
    {
        ToolDescriptor descriptor = ToolCatalog.All.Single(d => d.Name == name);

        descriptor.Description.Should().Contain("permanent").And.Contain("rolled back").And.Contain("undo_action");
        descriptor.Description.Should().NotContain("Rolled back: nothing changes in the model or the user's views.", "that sentence is false with 'permanent'");
        typeof(PermanentViewRequest).IsAssignableFrom(descriptor.RequestType).Should().BeTrue("a retry must not create the permanent view twice");
    }

    [Theory]
    [InlineData("capture_view")]
    [InlineData("capture_elements")]
    [InlineData("capture_sheet")]
    public void The_pure_capture_tools_are_rolled_back(string name)
    {
        ToolCatalog.All.Single(d => d.Name == name).Description.Should().Contain("Rolled back");
    }

    [Fact]
    public void The_structural_loads_list_is_paged()
    {
        typeof(PagedDocumentRequest).IsAssignableFrom(typeof(ListStructuralLoadsRequest)).Should().BeTrue();
        typeof(StructuralLoadsResult).GetProperty(nameof(StructuralLoadsResult.NextCursor)).Should().NotBeNull();
    }

    [Fact]
    public void Angles_are_degrees_in_the_parameter_tools()
    {
        string read = ToolCatalog.All.Single(d => d.Name == "get_parameters").Description;
        string write = ToolCatalog.All.Single(d => d.Name == "set_parameters").Description;

        read.Should().Contain("angles degrees").And.NotContain("radians");
        write.Should().Contain("degrees");
    }

    [Fact]
    public void The_export_description_stays_short()
    {
        ToolCatalog.All.Single(d => d.Name == "export").Description.Length.Should().BeLessThan(2_200);
    }
}
