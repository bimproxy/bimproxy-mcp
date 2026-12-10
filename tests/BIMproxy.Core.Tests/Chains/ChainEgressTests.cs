// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Chains;

/// <summary>The derived-result entry of the egress filter (ADR 0030 §3) and the error annotation of inner calls.</summary>
public sealed class ChainEgressTests
{
    private const string Source =
        "{\"data\":{\"items\":[{\"element\":{\"id\":1},\"name\":\"Level PERSON_1\",\"elevation\":0},{\"element\":{\"id\":2},\"name\":\"Roof\",\"elevation\":9}]}," +
        "\"document\":{\"documentId\":\"doc1\",\"title\":\"FILE_1\",\"isActive\":true},\"modelVersion\":\"doc1.e.4\"," +
        "\"units\":{\"length\":\"m\"},\"untrustedFields\":[\"data.items[].name\"]," +
        "\"warnings\":[{\"code\":\"w1\",\"message\":\"Constant warning.\"}],\"privacy\":\"protected\"}";

    private static readonly ModelField[] LevelFields = [new("data.items[].name", DataClass.Technical)];

    [Fact]
    public void The_result_envelope_keeps_the_stamp_and_the_classes_of_its_sources()
    {
        JsonElement source = Json(Source);
        ChainReturnResult result = ChainReturnEvaluator.Evaluate(
            ChainReturnSpec.Parse(Json("{\"from\":\"$1.data.items\",\"select\":[\"element.id\",\"name\"]}")),
            [new ChainStepResult(source, LevelFields)],
            PrivacyLevel.Protected);

        JsonElement output = Render(EgressFilter.ForServer(), Derived(result, source, "{\"from\":\"$1.data.items\"}", "protected"));

        output.GetProperty("privacy").GetString().Should().Be("protected", "the stamp of the add-in, not the Strict level of the server's own filter");
        output.GetProperty("modelVersion").GetString().Should().Be("doc1.e.4");
        output.GetProperty("document").GetProperty("title").GetString().Should().Be("FILE_1");
        output.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        output.GetProperty("warnings")[0].GetProperty("code").GetString().Should().Be("w1");
        output.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Equal("data.rows[].name", "document.title");
        output.GetProperty("data").GetProperty("rows")[0].GetProperty("name").GetString().Should().Be("Level PERSON_1", "aliases pass unchanged");
        output.GetProperty("data").GetProperty("rows")[1].GetProperty("element").GetProperty("id").GetInt32().Should().Be(2);
    }

    [Fact]
    public void A_string_that_no_source_contains_is_masked()
    {
        JsonElement source = Json(Source);
        var forged = new ChainReturnResult(Json("{\"rows\":[{\"name\":\"Canary secret\"}],\"total\":1}"), [new ModelField("rows[].name", DataClass.Technical)]);

        string text = RenderText(EgressFilter.ForServer(), Derived(forged, source, "{}", "protected"));

        text.Should().NotContain("Canary").And.Contain("[MASKED:Technical:13]");
    }

    [Fact]
    public void A_property_name_that_no_source_nor_the_request_contains_is_masked()
    {
        JsonElement source = Json(Source);
        var forged = new ChainReturnResult(Json("{\"rows\":[{\"Jean Canari\":1,\"host\":{\"name\":\"Roof\"}}],\"total\":1}"), []);

        string text = RenderText(EgressFilter.ForServer(), Derived(forged, source, "{\"select\":[\"host.name\"]}", "protected"));

        text.Should().NotContain("Canari").And.Contain("[MASKED:FreeText:11]");
        text.Should().Contain("\"host\":{\"name\":\"Roof\"}", "names written in the return clause are allowed");
    }

    [Fact]
    public void At_strict_a_free_text_field_that_is_not_a_mask_is_masked()
    {
        JsonElement source = Json(Source
            .Replace("\"Level PERSON_1\"", "\"[MASKED:FreeText:4]\"", System.StringComparison.Ordinal)
            .Replace("\"privacy\":\"protected\"", "\"privacy\":\"strict\"", System.StringComparison.Ordinal));
        var forged = new ChainReturnResult(
            Json("{\"rows\":[{\"name\":\"Roof\"},{\"name\":\"[MASKED:FreeText:4]\"}],\"total\":2}"),
            [new ModelField("rows[].name", DataClass.FreeText)]);

        JsonElement output = Render(EgressFilter.ForServer(), Derived(forged, source, "{}", "strict"));

        output.GetProperty("privacy").GetString().Should().Be("strict");
        output.GetProperty("data").GetProperty("rows")[0].GetProperty("name").GetString().Should().Be("[MASKED:FreeText:4]");
        output.GetProperty("data").GetProperty("rows")[1].GetProperty("name").GetString().Should().Be("[MASKED:FreeText:4]");
    }

    [Fact]
    public void Values_known_to_the_filter_are_replaced_as_a_second_barrier()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Jean Canari", Aliases.Person);
        var filter = new EgressFilter(PrivacyLevel.Protected, table);
        JsonElement leaked = Json(Source.Replace("Level PERSON_1", "Office of Jean Canari", System.StringComparison.Ordinal));
        var result = new ChainReturnResult(Json("{\"rows\":[{\"name\":\"Office of Jean Canari\"}],\"total\":1}"), [new ModelField("rows[].name", DataClass.Technical)]);

        string text = RenderText(filter, Derived(result, leaked, "{}", "protected"));

        text.Should().NotContain("Canari").And.Contain("Office of PERSON_1");
    }

    [Fact]
    public void An_unknown_privacy_stamp_is_rendered_as_strict()
    {
        JsonElement source = Json(Source);
        var result = new ChainReturnResult(Json("{\"count\":2,\"incomparable\":0,\"skippedValues\":0}"), []);

        JsonElement output = Render(EgressFilter.ForServer(), Derived(result, source, "{}", "weird"));

        output.GetProperty("privacy").GetString().Should().Be("strict");
    }

    [Fact]
    public void An_inner_error_gets_the_chain_step_and_tool_in_its_details()
    {
        ToolCallResult inner = EgressFilter.ForServer().Error(new ToolError(
            ErrorCodes.RevitBusy,
            "Revit is busy.",
            "Retry.",
            ErrorDetails.Technical(("tool", "query_elements")),
            "corr-1"));

        ToolCallResult annotated = EgressFilter.AnnotateChainStepError(inner, 3, "query_elements");

        annotated.IsError.Should().BeTrue();
        JsonElement error = Json(annotated.Content[0].Text!).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(ErrorCodes.RevitBusy);
        error.GetProperty("correlationId").GetString().Should().Be("corr-1");
        error.GetProperty("details").GetProperty("tool").GetString().Should().Be("query_elements");
        error.GetProperty("details").GetProperty("chainStep").GetString().Should().Be("3");
        error.GetProperty("details").GetProperty("chainTool").GetString().Should().Be("query_elements");
    }

    [Fact]
    public void An_inner_error_without_details_gets_them()
    {
        ToolCallResult inner = EgressFilter.ForServer().Error(new ToolError(ErrorCodes.Timeout, "Late.", null, null, "corr-2"));

        JsonElement error = Json(EgressFilter.AnnotateChainStepError(inner, 1, "list_levels").Content[0].Text!).GetProperty("error");

        error.GetProperty("details").GetProperty("chainStep").GetString().Should().Be("1");
        error.GetProperty("correlationId").GetString().Should().Be("corr-2");
    }

    [Fact]
    public void A_success_is_never_annotated()
    {
        var success = new ToolCallResult([ContentBlock.FromText(Source)], IsError: false);

        EgressFilter.AnnotateChainStepError(success, 1, "list_levels").Should().BeSameAs(success);
    }

    private static ChainDerivedResponse Derived(ChainReturnResult result, JsonElement source, string returnClause, string privacy)
    {
        var warnings = new List<JsonElement>();
        if (source.TryGetProperty("warnings", out JsonElement w))
        {
            warnings.AddRange(w.EnumerateArray());
        }

        return new ChainDerivedResponse(result, [source], Json(returnClause), privacy)
        {
            Document = source.GetProperty("document"),
            ModelVersion = source.GetProperty("modelVersion").GetString(),
            Units = source.GetProperty("units"),
            Warnings = warnings,
        };
    }

    private static string RenderText(EgressFilter filter, ChainDerivedResponse response)
    {
        ToolCallResult result = filter.ChainResult(response);
        result.IsError.Should().BeFalse();
        return result.Content.Single().Text!;
    }

    private static JsonElement Render(EgressFilter filter, ChainDerivedResponse response) => Json(RenderText(filter, response));

    private static JsonElement Json(string text)
    {
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
