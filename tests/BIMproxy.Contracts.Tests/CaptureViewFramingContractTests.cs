// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Vision;

namespace BIMproxy.Contracts.Tests;

public sealed class CaptureViewFramingContractTests
{
    [Fact]
    public void A_request_without_framing_still_parses_with_no_frame()
    {
        CaptureViewRequest? request = JsonSerializer.Deserialize("{\"viewId\":5}", ContractsJsonContext.Default.CaptureViewRequest);

        request.Should().NotBeNull();
        request!.ElementIds.Should().BeNull();
        request.Box.Should().BeNull();
        request.Margin.Should().BeNull();
    }

    [Fact]
    public void Framing_arguments_parse_as_elements_with_a_margin_or_as_a_box()
    {
        CaptureViewRequest? onElements = JsonSerializer.Deserialize("{\"viewId\":5,\"elementIds\":[7,8],\"margin\":1.5}", ContractsJsonContext.Default.CaptureViewRequest);
        CaptureViewRequest? onBox = JsonSerializer.Deserialize("{\"viewId\":5,\"box\":{\"min\":[0,0,0],\"max\":[4,3,2]}}", ContractsJsonContext.Default.CaptureViewRequest);

        onElements!.ElementIds.Should().Equal(7, 8);
        onElements.Margin.Should().Be(1.5);
        onBox!.Box!.Max.Should().Equal(4, 3, 2);
    }

    [Fact]
    public void The_framing_arguments_are_describe_only_so_the_tool_list_does_not_grow()
    {
        string[] described = [.. typeof(CaptureViewRequest).GetProperties()
            .Where(p => p.IsDefined(typeof(BIMproxy.Contracts.Tools.DescribeOnlyAttribute), inherit: true))
            .Select(p => p.Name)];

        described.Should().BeEquivalentTo(["Width", "ElementIds", "Box", "Margin"]);
    }

    [Fact]
    public void The_result_carries_the_frame_and_the_pixel_size_only_when_framed()
    {
        CaptureResult whole = Result(frame: null, metresPerPixel: null);
        CaptureResult framed = Result(new BoundingBox3D(new Point3D(1, 2, 0), new Point3D(5, 6, 3)), 0.00395);

        using JsonDocument wholeJson = JsonDocument.Parse(JsonSerializer.Serialize(whole, ContractsJsonContext.Default.CaptureResult));
        using JsonDocument framedJson = JsonDocument.Parse(JsonSerializer.Serialize(framed, ContractsJsonContext.Default.CaptureResult));

        wholeJson.RootElement.TryGetProperty("frame", out _).Should().BeFalse();
        wholeJson.RootElement.TryGetProperty("metresPerPixel", out _).Should().BeFalse();
        framedJson.RootElement.GetProperty("frame").GetProperty("max").GetProperty("x").GetDouble().Should().Be(5);
        framedJson.RootElement.GetProperty("metresPerPixel").GetDouble().Should().Be(0.00395);
    }

    private static CaptureResult Result(BoundingBox3D? frame, double? metresPerPixel) => new(
        new CapturedView(null, null, "FloorPlan", 50, Temporary: false),
        null,
        null,
        new ImageFacts("png", 1024, 768, 1000),
        [],
        new OcrCheck(OcrStatuses.Passed, 0),
        [],
        frame,
        metresPerPixel);
}
