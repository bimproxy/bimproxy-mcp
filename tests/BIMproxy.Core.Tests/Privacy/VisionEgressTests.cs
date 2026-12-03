// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>Second privacy barrier of the vision tools (docs/adr/0019-vision.md): text read in images, image egress.</summary>
public sealed class VisionEgressTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    [Fact]
    public void Lines_with_a_known_sensitive_value_or_personal_data_are_found_case_and_accent_insensitively()
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd("Canary Tower", Aliases.Project);
        var egress = new EgressFilter(PrivacyLevel.Protected, aliases);

        egress.FindSensitiveLines(["B L01", "ROOM CANARY TOWER 102", "3200", "contact: jean@example.com", "  ", "Niveau 1", "jean.canari@examplecom"])
            .Should().Equal(1, 3, 6);
    }

    [Fact]
    public void Nothing_is_flagged_in_the_open_level()
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd("Canary Tower", Aliases.Project);

        new EgressFilter(PrivacyLevel.Open, aliases).FindSensitiveLines(["Canary Tower"]).Should().BeEmpty();
    }

    [Fact]
    public void A_capture_is_sent_as_the_anonymized_envelope_then_the_image()
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd("Canary Tower", Aliases.Project);
        var egress = new EgressFilter(PrivacyLevel.Protected, aliases);
        var data = new CaptureResult(
            new CapturedView(new ElementRef(1, "u"), new ModelText("Plan Canary Tower", false, DataClass.Technical), "FloorPlan", 100, false),
            null,
            null,
            new ImageFacts("png", 1024, 600, Png.Length),
            ["annotations"],
            new OcrCheck(OcrStatuses.Passed, 0),
            []);
        var response = new ToolResponse<CaptureResult>(data, null, "v", null, [], []);

        ToolCallResult result = egress.SuccessWithImage(response, ContractsJsonContext.Default.ToolResponseCaptureResult, Png, "image/png");

        result.IsError.Should().BeFalse();
        result.Content.Should().HaveCount(2);
        result.Content[0].Type.Should().Be("text");
        result.Content[0].Text.Should().Contain("PROJECT_").And.NotContain("Canary");
        result.Content[1].Type.Should().Be("image");
        result.Content[1].MimeType.Should().Be("image/png");
        result.Content[1].Data.Should().Be(Convert.ToBase64String(Png));
    }

    [Fact]
    public void An_empty_image_is_refused()
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        var response = new ToolResponse<CaptureResult>(null!, null, "v", null, [], []);

        Action send = () => egress.SuccessWithImage(response, ContractsJsonContext.Default.ToolResponseCaptureResult, [], "image/png");

        send.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void What_the_ai_sees_lists_the_images_of_a_journaled_capture()
    {
        var result = new ToolCallResult([ContentBlock.FromText("{\"data\":{}}"), ContentBlock.FromImage(Convert.ToBase64String(Png), "image/png")], IsError: false);
        string journaled = JsonSerializer.Serialize(result, ContractsJsonContext.Default.ToolCallResult);

        AiViewPreview preview = AiViewPreviewBuilder.Build(journaled, null);

        preview.Images.Should().ContainSingle();
        preview.Images[0].MimeType.Should().Be("image/png");
        Convert.FromBase64String(preview.Images[0].Base64Data).Should().Equal(Png);
    }
}
