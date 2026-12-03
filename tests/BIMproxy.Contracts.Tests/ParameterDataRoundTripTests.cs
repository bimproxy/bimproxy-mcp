// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Contracts.Tests;

public sealed class ParameterDataRoundTripTests
{
    private static readonly JsonSerializerOptions Options = new();

    private static ParameterData Read(string json) => JsonSerializer.Deserialize<ParameterData>(json, Options);

    private static string Write(ParameterData value)
    {
        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        return JsonSerializer.Serialize(value, Options);
    }

    [Fact]
    public void Null_reads_as_no_value_and_writes_back_as_null()
    {
        ParameterData value = Read("null");

        value.Kind.Should().Be(ParameterValueKind.None);
        Write(value).Should().Be("null");
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("-7", -7)]
    [InlineData("2147483647", int.MaxValue)]
    public void A_whole_number_in_the_int32_range_round_trips_as_an_integer(string json, int expected)
    {
        ParameterData value = Read(json);

        value.Kind.Should().Be(ParameterValueKind.WholeNumber);
        value.IntegerValue.Should().Be(expected);
        Write(value).Should().Be(json);
    }

    [Theory]
    [InlineData("1.5", 1.5)]
    [InlineData("-0.25", -0.25)]
    [InlineData("3000000000", 3000000000d)]
    public void Any_other_number_round_trips_as_a_double(string json, double expected)
    {
        ParameterData value = Read(json);

        value.Kind.Should().Be(ParameterValueKind.RealNumber);
        value.DoubleValue.Should().Be(expected);
        Read(Write(value)).DoubleValue.Should().Be(expected);
    }

    [Fact]
    public void A_string_is_free_text_and_is_marked_truncated_when_it_ends_with_the_marker()
    {
        ParameterData plain = Read("\"Hello\"");
        ParameterData cut = Read(JsonSerializer.Serialize("Long text" + ModelText.TruncationMarker));

        plain.Kind.Should().Be(ParameterValueKind.Text);
        plain.TextValue!.Value.Value.Should().Be("Hello");
        plain.TextValue.Value.Class.Should().Be(DataClass.FreeText);
        plain.TextValue.Value.IsTruncated.Should().BeFalse();
        cut.TextValue!.Value.IsTruncated.Should().BeTrue();
        Write(plain).Should().Be("\"Hello\"");
    }

    [Fact]
    public void An_element_reference_round_trips_with_its_id_and_unique_id()
    {
        ParameterData value = Read("{\"id\":4294967296,\"uniqueId\":\"abc-123\"}");

        value.Kind.Should().Be(ParameterValueKind.ElementId);
        value.ElementValue!.Id.Should().Be(4294967296L);
        value.ElementValue.UniqueId.Should().Be("abc-123");
        Write(value).Should().Be("{\"id\":4294967296,\"uniqueId\":\"abc-123\"}");
    }

    [Theory]
    [InlineData("{\"id\":1}")]
    [InlineData("{\"uniqueId\":\"x\"}")]
    [InlineData("{}")]
    public void An_element_reference_without_both_fields_is_refused(string json)
    {
        Action read = () => Read(json);

        read.Should().Throw<JsonException>().WithMessage("*requires both*");
    }

    [Fact]
    public void An_element_reference_with_an_unknown_property_is_refused()
    {
        Action read = () => Read("{\"id\":1,\"uniqueId\":\"x\",\"extra\":2}");

        read.Should().Throw<JsonException>().WithMessage("*Unknown property*");
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("[1,2]")]
    public void A_boolean_or_an_array_is_not_a_parameter_value(string json)
    {
        Action read = () => Read(json);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_text_value_cannot_be_written_outside_the_egress_filter()
    {
        ParameterData value = Read("\"secret\"");

        Action write = () => JsonSerializer.Serialize(value, Options);

        write.Should().Throw<InvalidOperationException>();
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
