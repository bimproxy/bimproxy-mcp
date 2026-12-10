// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Errors;

/// <summary>An argument of the wrong JSON type is named with its expected type, so the AI fixes it in one turn.</summary>
public sealed class ArgumentErrorsTests
{
    private static BimproxyException Fail(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement arguments = document.RootElement.Clone();
        try
        {
            _ = arguments.Deserialize(ContractsJsonContext.Default.CreateWallRequest);
        }
        catch (JsonException ex)
        {
            return ArgumentErrors.Describe(ex, arguments, ContractsJsonContext.Default.CreateWallRequest, "create_wall");
        }

        throw new Xunit.Sdk.XunitException("The arguments were accepted: " + json);
    }

    [Fact]
    public void A_string_for_a_boolean_names_the_argument_the_expected_type_and_the_kind_received()
    {
        BimproxyException error = Fail("""{"points":[[0,0],[1,0]],"closed":"true","baseLevelId":1}""");

        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().Contain("'closed'").And.Contain("boolean").And.Contain("string");
        error.Hint.Should().Contain("'closed'").And.Contain("boolean");
        error.Message.Should().NotContain("true", "the value itself is never echoed");
    }

    [Theory]
    [InlineData("""{"points":[[0,0],{"x":1,"y":"2"}]}""", "points[1]")]
    [InlineData("""{"points":[[0,0],{"x":1,"y":2,"w":3}]}""", "points[1]")]
    [InlineData("""{"points":[[0,0],{"grid":["B"]}]}""", "points[1]")]
    [InlineData("""{"points":[[0,0],"B/2"]}""", "points[1]")]
    public void A_malformed_point_lists_the_accepted_forms_instead_of_expected_object_got_object(string json, string path)
    {
        BimproxyException error = Fail(json);

        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().Contain("'" + path + "'").And.Contain("not a valid point")
            .And.Contain("[x, y]").And.Contain("{x, y}").And.Contain("{grid:[a,b]}").And.NotContain("got object");
        error.Hint.Should().Contain("create_wall");
    }

    [Fact]
    public void A_string_for_a_number_is_named_with_the_number_type()
    {
        BimproxyException error = Fail("""{"points":[[0,0],[1,0]],"height":"3","baseLevelId":1}""");

        error.Message.Should().Contain("'height'").And.Contain("expected number").And.Contain("got string");
    }

    [Fact]
    public void A_missing_required_argument_is_named_whatever_the_framework_message_says()
    {
        BimproxyException error = Fail("""{"points":[[0,0],[1,0]]}""");

        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().Contain("Missing required argument").And.Contain("baseLevelId");
        error.Hint.Should().Contain("create_wall");
    }

    [Fact]
    public void An_unknown_argument_is_named_and_the_valid_ones_are_listed()
    {
        BimproxyException error = Fail("""{"points":[[0,0],[1,0]],"colour":"red"}""");

        error.Message.Should().Contain("Unknown argument 'colour'");
        error.Hint.Should().Contain("closed").And.Contain("height");
    }

    [Fact]
    public void A_wrong_type_inside_an_array_names_the_path()
    {
        BimproxyException error = Fail("""{"points":"0,0 1,0"}""");

        error.Message.Should().Contain("'points'").And.Contain("array");
    }
}
