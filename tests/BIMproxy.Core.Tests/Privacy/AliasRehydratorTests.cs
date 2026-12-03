// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class AliasRehydratorTests
{
    [Fact]
    public void Whole_alias_value_is_replaced_with_real_value()
    {
        var table = new AliasTable();
        string alias = table.GetOrAdd("Canary Tower", Aliases.Project);

        string rehydrated = AliasRehydrator.RehydrateText(alias, PrivacyLevel.Protected, table);

        rehydrated.Should().Be("Canary Tower");
    }

    [Fact]
    public void Alias_inside_text_and_multiple_aliases_are_replaced()
    {
        var table = new AliasTable();
        string project = table.GetOrAdd("Canary Tower", Aliases.Project);
        string person = table.GetOrAdd("Jean Canari", Aliases.Person);

        string rehydrated = AliasRehydrator.RehydrateText(
            $"Note for {project} - reviewed by {person} ({project})",
            PrivacyLevel.Protected,
            table);

        rehydrated.Should().Be("Note for Canary Tower - reviewed by Jean Canari (Canary Tower)");
    }

    [Fact]
    public void Alias_matching_is_case_sensitive()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);

        string rehydrated = AliasRehydrator.RehydrateText("project_1 stays lowercase", PrivacyLevel.Protected, table);

        rehydrated.Should().Be("project_1 stays lowercase");
    }

    [Fact]
    public void Unknown_alias_shaped_tokens_fail_with_unknown_alias_and_details()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);

        Action act = () => AliasRehydrator.RehydrateText(
            "Check PROJECT_1 and PROJECT_99 and PERSON_2 and PROJECT_99",
            PrivacyLevel.Protected,
            table);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.UnknownAlias);
        ex.Hint.Should().Contain("only aliases returned by BIMproxy");
        ex.Details.Should().NotBeNull();
        ex.Details!["unknownAliases"].Value.Should().Be("PROJECT_99, PERSON_2");
    }

    [Fact]
    public void Escaped_alias_writes_literal_token_without_lookup_or_error()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);

        string rehydrated = AliasRehydrator.RehydrateText(
            @"Literal \PROJECT_1 and \PERSON_9 alongside real PROJECT_1",
            PrivacyLevel.Protected,
            table);

        rehydrated.Should().Be("Literal PROJECT_1 and PERSON_9 alongside real Canary Tower");
    }

    [Theory]
    [InlineData("LEVEL_1")]
    [InlineData("WALL_01")]
    [InlineData("A_1")]
    [InlineData("TEXT_0")]
    [InlineData("PROJECT_01")]
    [InlineData(@"\LEVEL_1")]
    [InlineData("MYPROJECT_1")]
    public void Real_names_that_are_not_alias_tokens_pass_through_untouched(string text)
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);

        AliasRehydrator.RehydrateText("Name " + text + " end", PrivacyLevel.Protected, table).Should().Be("Name " + text + " end");
    }

    [Fact]
    public void Open_privacy_level_leaves_aliases_and_escapes_untouched()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);

        string text = @"PROJECT_1 and UNKNOWN_99 and \PROJECT_1";
        string rehydrated = AliasRehydrator.RehydrateText(text, PrivacyLevel.Open, table);

        rehydrated.Should().Be(text);
    }

    [Fact]
    public void Request_rehydration_only_touches_properties_marked_ModelTextInput()
    {
        var table = new AliasTable();
        string project = table.GetOrAdd("Canary Tower", Aliases.Project);
        string client = table.GetOrAdd("Canary Client SA", Aliases.Client);
        var egress = new EgressFilter(PrivacyLevel.Protected, table);

        var request = new SampleWriteRequest
        {
            IdempotencyKey = "REQ_999",
            TechnicalCode = "WALL_42",
            Comment = $"{project} - phase 2",
            Tags = [$"{client}", @"\PROJECT_1"],
            Items =
            [
                new SamplePositionalItem($"{project} item", "CODE_77"),
            ],
            DynamicText = JsonDocument.Parse($"\"{project} dynamic\"").RootElement.Clone(),
            DynamicNumber = JsonDocument.Parse("42.5").RootElement.Clone(),
        };

        SampleWriteRequest result = AliasRehydrator.Rehydrate(
            request,
            AliasRehydratorTestJsonContext.Default.SampleWriteRequest,
            egress);

        result.IdempotencyKey.Should().Be("REQ_999");
        result.TechnicalCode.Should().Be("WALL_42");
        result.Comment.Should().Be("Canary Tower - phase 2");
        result.Tags.Should().Equal("Canary Client SA", "PROJECT_1");
        result.Items.Should().ContainSingle();
        result.Items[0].Label.Should().Be("Canary Tower item");
        result.Items[0].TechnicalKey.Should().Be("CODE_77");
        result.DynamicText!.Value.GetString().Should().Be("Canary Tower dynamic");
        result.DynamicNumber!.Value.GetDouble().Should().Be(42.5);
    }

    [Fact]
    public void Request_rehydration_is_noop_in_open_level()
    {
        var table = new AliasTable();
        var egress = new EgressFilter(PrivacyLevel.Open, table);
        var request = new SampleWriteRequest
        {
            Comment = "UNKNOWN_123",
        };

        SampleWriteRequest result = AliasRehydrator.Rehydrate(
            request,
            AliasRehydratorTestJsonContext.Default.SampleWriteRequest,
            egress);

        result.Should().BeSameAs(request);
        result.Comment.Should().Be("UNKNOWN_123");
    }

    [Fact]
    public void Round_trip_read_write_read_preserves_real_value_in_model_and_alias_in_ai_response()
    {
        var table = new AliasTable();
        var egress = new EgressFilter(PrivacyLevel.Protected, table);

        // Step 1: initial read exposes alias PROJECT_1 for "Canary Tower".
        var readEnvelope = new ToolResponse<SampleReadPayload>(
            new SampleReadPayload(new ModelText("Canary Tower", false, DataClass.ProjectIdentity)),
            new DocumentRef("doc-1", new ModelText("Building.rvt", false, DataClass.FilePath), true),
            "1",
            null,
            ["data.text"],
            []);
        ToolCallResult initialRead = egress.Success(readEnvelope, AliasRehydratorTestJsonContext.Default.ToolResponseSampleReadPayload);
        using JsonDocument readJson = JsonDocument.Parse(initialRead.Content[0].Text!);
        string aliasFromRead = readJson.RootElement.GetProperty("data").GetProperty("text").GetString()!;
        aliasFromRead.Should().Be("PROJECT_1");

        // Step 2: AI writes "PROJECT_1 - test". Rehydrator produces real value for Revit.
        var writeRequest = new SampleWriteRequest { Comment = aliasFromRead + " - test" };
        SampleWriteRequest rehydrated = AliasRehydrator.Rehydrate(
            writeRequest,
            AliasRehydratorTestJsonContext.Default.SampleWriteRequest,
            egress);
        rehydrated.Comment.Should().Be("Canary Tower - test");

        // Step 3: reading back the written value through EgressFilter returns the alias again.
        var readBackEnvelope = new ToolResponse<SampleReadPayload>(
            new SampleReadPayload(new ModelText(rehydrated.Comment!, false, DataClass.FreeText)),
            new DocumentRef("doc-1", new ModelText("Building.rvt", false, DataClass.FilePath), true),
            "2",
            null,
            ["data.text"],
            []);
        ToolCallResult readBack = egress.Success(readBackEnvelope, AliasRehydratorTestJsonContext.Default.ToolResponseSampleReadPayload);
        using JsonDocument readBackJson = JsonDocument.Parse(readBack.Content[0].Text!);
        readBackJson.RootElement.GetProperty("data").GetProperty("text").GetString().Should().Be("PROJECT_1 - test");
        readBack.Content[0].Text.Should().NotContain("Canary Tower");
    }
}

internal sealed record SamplePositionalItem([ModelTextInput] string Label, string TechnicalKey);

internal sealed record SampleWriteRequest : WriteRequest
{
    public string? TechnicalCode { get; init; }

    [ModelTextInput]
    public string? Comment { get; init; }

    [ModelTextInput]
    public IReadOnlyList<string>? Tags { get; init; }

    public IReadOnlyList<SamplePositionalItem>? Items { get; init; }

    [ModelTextInput]
    public JsonElement? DynamicText { get; init; }

    [ModelTextInput]
    public JsonElement? DynamicNumber { get; init; }
}

internal sealed record SampleReadPayload(ModelText Text);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SampleWriteRequest))]
[JsonSerializable(typeof(ToolResponse<SampleReadPayload>))]
internal sealed partial class AliasRehydratorTestJsonContext : JsonSerializerContext;
