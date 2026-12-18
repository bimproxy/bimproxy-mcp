// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;

namespace BIMproxy.Contracts.Tests;

public sealed class GetSketchContractTests
{
    [Fact]
    public void Request_requires_ids_rejects_unknown_fields_and_reads_the_frame()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.GetSketchRequest);
        missing.Should().Throw<JsonException>();

        Action unknown = () => JsonSerializer.Deserialize("{\"ids\":[1],\"detail\":\"curves\"}", ContractsJsonContext.Default.GetSketchRequest);
        unknown.Should().Throw<JsonException>();

        GetSketchRequest? defaults = JsonSerializer.Deserialize("{\"ids\":[101,102]}", ContractsJsonContext.Default.GetSketchRequest);
        defaults!.Ids.Should().Equal(101L, 102L);
        defaults.Frame.Should().BeNull();

        GetSketchRequest? shared = JsonSerializer.Deserialize("{\"ids\":[101],\"frame\":\"internal\"}", ContractsJsonContext.Default.GetSketchRequest);
        shared!.Frame.Should().Be(CoordinateFrames.Internal);
    }

    [Fact]
    public void Ids_are_bounded_from_1_to_20_and_the_frame_is_one_of_the_three_frames()
    {
        ItemCountAttribute count = typeof(GetSketchRequest).GetProperty(nameof(GetSketchRequest.Ids))!.GetCustomAttribute<ItemCountAttribute>()!;
        (count.Minimum, count.Maximum).Should().Be((1, GetSketchTool.MaxBatchSize));
        GetSketchTool.MaxBatchSize.Should().Be(20);

        AllowedStringValuesAttribute frames = typeof(GetSketchRequest).GetProperty(nameof(GetSketchRequest.Frame))!.GetCustomAttribute<AllowedStringValuesAttribute>()!;
        frames.Values.Should().BeEquivalentTo(CoordinateFrames.Project, CoordinateFrames.Internal, CoordinateFrames.Shared);
    }

    [Fact]
    public void Descriptor_is_a_read_tool_of_the_elements_toolset_without_model_text_and_under_budget()
    {
        ToolDescriptor descriptor = GetSketchTool.Descriptor;

        ToolCatalog.All.Should().Contain(descriptor);
        descriptor.Name.Should().Be("get_sketch");
        descriptor.Toolset.Should().Be(Toolsets.Elements);
        descriptor.Risk.Should().Be(RiskLevel.Read);
        descriptor.ModelFields.Select(f => f.Path).Should().Equal("document.title");
        descriptor.Description.Length.Should().BeLessThan(6000);
        GetSketchTool.MaxCurvesPerElement.Should().Be(500);
    }

    [Fact]
    public void Response_writes_points_as_arrays_keeps_explicit_null_loops_and_the_slope_data_of_a_roof_edge()
    {
        var response = new ToolResponse<GetSketchResult>(
            new GetSketchResult(
                CoordinateFrames.Project,
                GeometryUnits.MetresProjectNorth,
                [
                    new SketchItem(
                        new ElementRef(1001, "u-1001"),
                        SketchKinds.RoofFootprint,
                        LevelId: 55,
                        new SketchPlaneInfo([0, 0, 6.4], [0, 0, 1]),
                        [
                            [
                                new SketchCurve(CurveKinds.Line, [0, 0, 6.4], [6, 0, 6.4], DefinesSlope: true, SlopeDegrees: 30, Overhang: 0.5),
                                new SketchCurve(
                                    CurveKinds.Arc,
                                    [6, 0, 6.4],
                                    [6, 4, 6.4],
                                    Center: [6, 2, 6.4],
                                    Radius: 2,
                                    Through: [8, 2, 6.4],
                                    DefinesSlope: false),
                            ],
                        ]),
                    new SketchItem(new ElementRef(311, "u-311"), SketchKinds.WallProfile, null, null, Loops: null, Reason: SketchUnavailableReasons.NoSketch),
                    new SketchItem(new ElementRef(312, "u-312"), Kind: null, null, null, Loops: null, Reason: SketchUnavailableReasons.NotSketchBased),
                ],
                [99999L]),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            ["document.title"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseGetSketchResult);

        json.Should().Contain(
            "\"elements\":[{\"element\":{\"id\":1001,\"uniqueId\":\"u-1001\"},\"kind\":\"roof_footprint\",\"levelId\":55," +
            "\"plane\":{\"origin\":[0,0,6.4],\"normal\":[0,0,1]},\"loops\":[[" +
            "{\"kind\":\"line\",\"start\":[0,0,6.4],\"end\":[6,0,6.4],\"definesSlope\":true,\"slopeDegrees\":30,\"overhang\":0.5}," +
            "{\"kind\":\"arc\",\"start\":[6,0,6.4],\"end\":[6,4,6.4],\"center\":[6,2,6.4],\"radius\":2,\"through\":[8,2,6.4],\"definesSlope\":false}]]},");
        json.Should().Contain("{\"element\":{\"id\":311,\"uniqueId\":\"u-311\"},\"kind\":\"wall_profile\",\"loops\":null,\"reason\":\"no_sketch\"}");
        json.Should().Contain("{\"element\":{\"id\":312,\"uniqueId\":\"u-312\"},\"loops\":null,\"reason\":\"not_sketch_based\"}");
        json.Should().Contain("\"notFound\":[99999]");
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
