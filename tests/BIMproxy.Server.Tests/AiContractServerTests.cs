// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Categories;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Links;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Docs;
using BIMproxy.Server.Revit;
using BIMproxy.Server.Tools;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>What the AI sees of the server: schema bounds, error mapping, response budget, automatic idempotency keys, generated reference.</summary>
public sealed class AiContractServerTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_sessions))
        {
            Directory.Delete(_sessions, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    // ---- schema bounds -------------------------------------------------------------------------------------------

    [Fact]
    public void The_limit_of_a_list_is_a_bounded_integer_in_the_schema()
    {
        JsonElement limit = Properties(ListLevelsTool.Descriptor).GetProperty("limit");

        limit.GetProperty("minimum").GetDouble().Should().Be(1);
        limit.GetProperty("maximum").GetDouble().Should().Be(500);
    }

    [Fact]
    public void The_id_list_of_a_write_tool_has_item_bounds_in_the_schema()
    {
        JsonElement ids = Properties(DeleteElementsTool.Descriptor).GetProperty("ids");

        ids.GetProperty("minItems").GetInt32().Should().Be(1);
        ids.GetProperty("maxItems").GetInt32().Should().Be(500);
    }

    [Fact]
    public void The_kind_filters_of_categories_and_links_are_enums_in_the_schema()
    {
        string[] categories = Properties(ListCategoriesTool.Descriptor).GetProperty("kind").GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();
        string[] links = Properties(ListLinksTool.Descriptor).GetProperty("kind").GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();

        categories.Should().BeEquivalentTo("model", "annotation", "analytical", "internal");
        links.Should().BeEquivalentTo("revit", "cad", "image", "pointCloud");
    }

    private static JsonElement Properties(ToolDescriptor descriptor) =>
        ToolSchemaBuilder.BuildInputSchema(descriptor).GetProperty("properties");

    // ---- add-in errors -------------------------------------------------------------------------------------------

    [Fact]
    public void Too_many_concurrent_requests_become_revit_busy_with_a_hint()
    {
        BimproxyException mapped = RevitGateway.MapRpcError(new JsonRpcException(JsonRpcErrorCodes.InvalidRequest, "Too many concurrent requests."));

        mapped.Code.Should().Be(ErrorCodes.RevitBusy);
        mapped.Hint.Should().Contain("Wait");
        mapped.Message.Should().NotContain("concurrent requests.");
    }

    [Fact]
    public void A_limit_error_of_the_add_in_keeps_its_code_and_gets_a_hint()
    {
        BimproxyException mapped = RevitGateway.MapRpcError(new JsonRpcException(JsonRpcErrorCodes.InvalidRequest, "whatever", ErrorCodes.LimitExceeded));

        mapped.Code.Should().Be(ErrorCodes.LimitExceeded);
        mapped.Hint.Should().Contain("smaller");
    }

    [Theory]
    [InlineData(JsonRpcErrorCodes.Unauthorized, ErrorCodes.RevitUnavailable)]
    [InlineData(JsonRpcErrorCodes.ProtocolMismatch, ErrorCodes.RevitUnavailable)]
    [InlineData(JsonRpcErrorCodes.InvalidParams, ErrorCodes.InvalidArguments)]
    [InlineData(JsonRpcErrorCodes.InternalError, ErrorCodes.InternalError)]
    [InlineData(JsonRpcErrorCodes.MethodNotFound, ErrorCodes.InternalError)]
    public void Other_add_in_errors_map_to_a_stable_code(int rpcCode, string expected)
    {
        BimproxyException mapped = RevitGateway.MapRpcError(new JsonRpcException(rpcCode, "secret detail of the add-in"));

        mapped.Code.Should().Be(expected);
        mapped.Message.Should().NotContain("secret detail");
    }

    [Fact]
    public async Task A_call_too_large_for_the_pipe_is_refused_before_sending_and_the_connection_survives()
    {
        int calls = 0;
        BimproxyLimits limits = BimproxyLimits.Default with { MaxMessageBytes = 64 * 1024 };
        await using Harness h = Harness.Create(_sessions, _ =>
        {
            Interlocked.Increment(ref calls);
            return FakeRevitHost.CannedResult();
        }, limits);

        CallToolResult tooLarge = await h.CallAsync(ListLevelsTool.Name, new { documentId = new string('a', 100_000) });
        CallToolResult after = await h.CallAsync(ListLevelsTool.Name, new { });

        ErrorCodeOf(tooLarge).Should().Be(ErrorCodes.LimitExceeded);
        TextOf(tooLarge).Should().Contain("Split the request");
        calls.Should().Be(1, "only the second call reached the add-in");
        after.IsError.Should().NotBe(true, "the oversized argument must not reset a healthy session");
    }

    // ---- response budget -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_page_over_the_budget_is_asked_again_with_a_smaller_limit_and_keeps_its_cursor()
    {
        var limitsSeen = new List<int?>();
        await using Harness h = Harness.Create(_sessions, call =>
        {
            int? limit = call.Arguments.TryGetProperty("limit", out JsonElement value) ? value.GetInt32() : null;
            lock (limitsSeen)
            {
                limitsSeen.Add(limit);
            }

            return Page(limit ?? 100, 100, itemChars: 600);
        });

        CallToolResult result = await h.CallAsync(ListLevelsTool.Name, new { });

        result.IsError.Should().NotBe(true);
        TextOf(result).Length.Should().BeLessThan(BimproxyLimits.Default.ResponseBudgetChars);
        limitsSeen.Should().HaveCount(2);
        limitsSeen[0].Should().BeNull();
        limitsSeen[1].Should().BeInRange(30, 99);
        using JsonDocument doc = JsonDocument.Parse(TextOf(result));
        doc.RootElement.GetProperty("data").GetProperty("nextCursor").GetString().Should().StartWith("c1.");
    }

    [Fact]
    public async Task A_page_within_the_budget_is_not_asked_again()
    {
        int calls = 0;
        await using Harness h = Harness.Create(_sessions, _ =>
        {
            Interlocked.Increment(ref calls);
            return Page(20, 20, itemChars: 600);
        });

        CallToolResult result = await h.CallAsync(ListLevelsTool.Name, new { });

        result.IsError.Should().NotBe(true);
        calls.Should().Be(1);
    }

    [Fact]
    public void The_shrunk_limit_aims_below_the_budget_and_needs_a_page_of_two_items()
    {
        ToolCallResult big = Page(100, 100, itemChars: 1000);
        long chars = big.Content[0].Text!.Length;

        int? shrunk = ToolCallBridge.ShrunkLimit(big, chars, 50_000);

        shrunk.Should().BeInRange(30, 50);
        ToolCallBridge.ShrunkLimit(Page(1, 1, itemChars: 90_000), 90_000, 50_000).Should().BeNull();
        ToolCallBridge.ShrunkLimit(Ok("{\"data\":{\"value\":1}}"), 10, 5).Should().BeNull();
    }

    [Fact]
    public async Task A_write_response_above_the_cap_says_the_change_was_applied()
    {
        BimproxyLimits limits = BimproxyLimits.Default with { MaxResponseChars = 1000 };
        await using Harness h = Harness.Create(_sessions, _ => Ok("{\"data\":{\"note\":\"" + new string('x', 5000) + "\"}}"), limits);

        CallToolResult result = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 1 } });

        ErrorCodeOf(result).Should().Be(ErrorCodes.LimitExceeded);
        TextOf(result).Should().Contain("was applied").And.Contain("undo_action");
        TextOf(result).Length.Should().BeLessThan(1000);
    }

    // ---- automatic idempotency keys ------------------------------------------------------------------------------

    [Fact]
    public async Task A_repeated_write_replays_until_an_undo_then_runs_again_and_another_document_is_another_call()
    {
        int executions = 0;
        await using Harness h = Harness.Create(_sessions, call =>
        {
            if (string.Equals(call.Tool, DeleteElementsTool.Name, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref executions);
            }

            return Ok("{\"data\":{\"done\":true},\"document\":{\"documentId\":\"fakedoc\",\"title\":\"x\",\"isActive\":true}}");
        });

        // A read first: the session then knows the active document, which is part of the automatic key.
        _ = await h.CallAsync(ListLevelsTool.Name, new { });
        _ = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 5 } });
        _ = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 5 } });
        executions.Should().Be(1, "an identical retry replays");

        _ = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 5 }, documentId = "other" });
        executions.Should().Be(2, "the same call on another document is another call");

        _ = await h.CallAsync(UndoActionTool.Name, new { });
        _ = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 5 } });
        executions.Should().Be(3, "redo after undo is a new change, not a replay");
    }

    // ---- generated reference -------------------------------------------------------------------------------------

    [Fact]
    public void The_generated_reference_lists_the_error_codes_and_the_privacy_field_and_uses_a_plain_separator()
    {
        string markdown = ToolDocsGenerator.Generate(new McpToolCatalog());

        markdown.Should().Contain("## Error codes").And.Contain("`privacy`");
        foreach (string code in new[] { ErrorCodes.InvalidArguments, ErrorCodes.RevitBusy, ErrorCodes.LimitExceeded, ErrorCodes.CircuitOpen })
        {
            markdown.Should().Contain("| `" + code + "` |");
        }

        markdown.Should().NotContain("·", "the separator does not depend on the console code page");
        markdown.Should().Contain("| toolset `core` | risk `Read` |");
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private static ToolCallResult Ok(string json) => new([Contracts.Ipc.ContentBlock.FromText(json)], IsError: false);

    private static ToolCallResult Page(int count, int total, int itemChars)
    {
        var builder = new StringBuilder("{\"data\":{\"items\":[");
        for (int i = 0; i < count; i++)
        {
            builder.Append(i == 0 ? "\"" : ",\"").Append(new string('x', itemChars)).Append('"');
        }

        builder.Append("],\"totalCount\":").Append(total).Append(",\"nextCursor\":").Append(count < total ? "\"RAW\"" : "null");
        builder.Append("},\"document\":{\"documentId\":\"fakedoc\",\"title\":\"x\",\"isActive\":true}}");
        return Ok(builder.ToString());
    }

    private static string TextOf(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static string ErrorCodeOf(CallToolResult result)
    {
        using JsonDocument doc = JsonDocument.Parse(TextOf(result));
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly FakeRevitHost _revit;
        private readonly RevitGateway _gateway;
        private readonly ToolCallBridge _bridge;
        private readonly ToolsetSessionState _session = new();

        private Harness(FakeRevitHost revit, RevitGateway gateway, ToolCallBridge bridge)
        {
            _revit = revit;
            _gateway = gateway;
            _bridge = bridge;
        }

        public static Harness Create(string sessions, Func<ToolCallParams, ToolCallResult> responder, BimproxyLimits? limits = null)
        {
            BimproxyLimits effective = limits ?? BimproxyLimits.Default;
            var catalog = new McpToolCatalog();
            EgressFilter egress = EgressFilter.ForServer();
            var revit = new FakeRevitHost(sessions, responder);
            var gateway = new RevitGateway(new SessionStore(sessions), effective, egress, NullLogger<RevitGateway>.Instance);
            var bridge = new ToolCallBridge(catalog, gateway, new ServerToolExecutor(catalog, egress, gateway), effective, egress);
            return new Harness(revit, gateway, bridge);
        }

        public Task<CallToolResult> CallAsync(string name, object arguments)
        {
            JsonElement element = JsonSerializer.SerializeToElement(arguments);
            var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                dictionary[property.Name] = property.Value.Clone();
            }

            return _bridge.CallAsync(name, dictionary, _session, "tests", TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _gateway.Dispose();
            await _revit.DisposeAsync();
        }
    }
}
