// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Revit;
using BIMproxy.Server.Tools;
using BIMproxy.Transport.Discovery;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BIMproxy.Server.Tests;

/// <summary>
/// The read prefix of <c>execute_batch</c> (ADR 0030 phase 2) through a real MCP client and server against a fake Revit host:
/// the host always receives an ordinary batch, and confirmation, dry run, idempotency, the model version check and the circuit
/// breaker work as for any batch.
/// </summary>
public sealed class ExecuteBatchReadPrefixTests : IAsyncLifetime
{
    private const int PageSize = 500;

    private const string S5Arguments = """
        {
          "read": { "steps": [ { "tool": "query_elements", "arguments": { "categories": ["OST_Walls"],
            "parameterFilters": [ { "parameter": "ALL_MODEL_INSTANCE_COMMENTS", "op": "hasNoValue" } ], "fields": [] } } ] },
          "operations": [ { "tool": "set_parameters", "arguments": { "changes": {
            "forEach": "$read.1.data.items",
            "item": { "id": "$item.element.id", "parameter": "ALL_MODEL_INSTANCE_COMMENTS", "value": "Revu" } } } } ]
        }
        """;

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

    [Fact]
    public async Task The_s5_shape_sends_one_ordinary_batch_of_three_set_parameters_of_500_changes()
    {
        var model = new FakeModel(walls: 1500);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);
        CallToolResult result = await fixture.Client.CallToolAsync(
            ExecuteBatchTool.Name,
            Parse(S5Arguments),
            new ImmediateProgress(_ => { }),
            cancellationToken: TestContext.Current.CancellationToken);

        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        ToolCallParams[] calls = [.. revit.Calls.Where(c => c.Tool != "list_documents")];
        calls.Select(c => c.Tool).Should().Equal("query_elements", "query_elements", "query_elements", "execute_batch");
        calls[1].Arguments.GetProperty("cursor").GetString().Should().Be("p2", "the server followed nextCursor");
        calls.Take(3).Should().OnlyContain(c => c.ChainId == calls[3].CallId, "the reads are journaled under the chain id of the batch call");
        calls[3].ChainId.Should().BeNull("the batch itself is an ordinary call");
        calls[0].ChainDefinition.Should().NotBeNull().And.Contain("query_elements").And.NotContain("operations");

        JsonElement batch = calls[3].Arguments;
        batch.TryGetProperty("read", out _).Should().BeFalse("Revit receives an ordinary batch");
        batch.GetProperty("modelVersion").GetString().Should().Be("doc1.e.1", "the model version of the read");
        JsonElement[] operations = [.. batch.GetProperty("operations").EnumerateArray()];
        operations.Should().HaveCount(3);
        foreach (JsonElement operation in operations)
        {
            operation.GetProperty("tool").GetString().Should().Be("set_parameters");
            operation.TryGetProperty("forEach", out _).Should().BeFalse();
            operation.GetProperty("arguments").GetProperty("changes").GetArrayLength().Should().Be(500);
        }

        operations.SelectMany(o => o.GetProperty("arguments").GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("id").GetInt64()))
            .Should().Equal(Enumerable.Range(1, 1500).Select(i => (long)(100_000 + i)));
        operations[0].GetProperty("arguments").GetProperty("changes")[0].GetProperty("value").GetString().Should().Be("Revu");

        using JsonDocument doc = JsonDocument.Parse(text);
        JsonElement read = doc.RootElement.GetProperty("data").GetProperty("data").GetProperty("read");
        read.GetProperty("rows").GetInt32().Should().Be(1500);
        read.GetProperty("innerCalls").GetInt32().Should().Be(3);
        text.Should().NotContain("WALL_", "the rows of the read never reach the AI");

        // The order is checked where the server sends it. The MCP client dispatches the progress notifications it receives
        // concurrently, so the order in which a client callback runs says nothing about the order of the wire.
        float[] wire = [.. fixture.SentProgress];
        wire.Should().NotBeEmpty();
        wire.Should().BeInAscendingOrder("progress continues through the read, then the write, and never goes backwards");
    }

    [Fact]
    public async Task The_write_response_for_1500_changes_is_measured_against_the_response_cap()
    {
        var model = new FakeModel(walls: 1500) { FullResult = true };
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);

        // The add-in lists every modified element (batch and steps) and 200 changes. The existing cap
        // turns this into "applied, but too large" (limit_exceeded).
        model.LastResponseChars.Should().BeGreaterThan(BimproxyLimits.Default.MaxResponseChars);
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "bimproxy-p06-response-size.txt"), model.LastResponseChars.ToString(CultureInfo.InvariantCulture));
        ErrorCode(result).Should().Be(ErrorCodes.LimitExceeded);
        Text(result).Should().Contain("applied");
        model.Applied.Should().Be(1500);
    }

    [Fact]
    public async Task A_dry_run_reads_expands_and_applies_nothing()
    {
        var model = new FakeModel(walls: 3);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);
        Dictionary<string, object?> arguments = Parse(S5Arguments);
        arguments["dryRun"] = true;

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, arguments, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        ToolCallParams batch = revit.Calls.Single(c => c.Tool == "execute_batch");
        batch.Arguments.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        batch.Arguments.GetProperty("operations")[0].GetProperty("arguments").GetProperty("changes").GetArrayLength().Should().Be(3);
        model.Applied.Should().Be(0);
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        doc.RootElement.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Confirmation_by_the_ai_calling_again_reads_again_and_sends_the_new_batch_with_confirm()
    {
        var model = new FakeModel(walls: 3) { RequireConfirmation = true };
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);

        CallToolResult first = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);
        ErrorCode(first).Should().Be(ErrorCodes.ConfirmationRequired);
        model.Applied.Should().Be(0);

        Dictionary<string, object?> confirmed = Parse(S5Arguments);
        confirmed["confirm"] = true;
        CallToolResult second = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, confirmed, cancellationToken: TestContext.Current.CancellationToken);

        second.IsError.Should().NotBe(true, Text(second));
        Tools(revit).Should().Equal("query_elements", "execute_batch", "query_elements", "execute_batch");
        revit.Calls.Last().Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
        model.Applied.Should().Be(3);
    }

    [Fact]
    public async Task A_confirmation_replayed_by_the_server_sends_the_expanded_batch_without_reading_again()
    {
        var model = new FakeModel(walls: 3) { RequireConfirmation = true };
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        int prompts = 0;
        await using Fixture fixture = await Fixture.CreateAsync(_sessions, elicit: (_, _) =>
        {
            Interlocked.Increment(ref prompts);
            return ValueTask.FromResult(new ElicitResult
            {
                Action = "accept",
                Content = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["approve"] = JsonDocument.Parse("true").RootElement.Clone() },
            });
        });

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        prompts.Should().Be(1);
        ToolCallParams[] calls = [.. revit.Calls.Where(c => c.Tool != "list_documents")];
        calls.Select(c => c.Tool).Should().Equal("query_elements", "execute_batch", "execute_batch");
        calls[2].Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
        calls[2].Arguments.GetProperty("operations").GetRawText().Should().Be(calls[1].Arguments.GetProperty("operations").GetRawText());
        calls[2].Arguments.TryGetProperty("read", out _).Should().BeFalse();
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        doc.RootElement.GetProperty("data").GetProperty("data").GetProperty("read").GetProperty("rows").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task The_same_call_sent_twice_replays_the_stored_result_without_reading_or_writing_again()
    {
        var model = new FakeModel(walls: 3);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);

        // A conversation reads before it writes: the session then knows its document (part of the derived key).
        _ = await fixture.Client.CallToolAsync("query_elements", Parse("{\"fields\":[],\"limit\":1}"), cancellationToken: TestContext.Current.CancellationToken);
        CallToolResult first = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);
        model.Version = "doc1.e.2";
        CallToolResult second = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);

        first.IsError.Should().NotBe(true, Text(first));
        second.IsError.Should().NotBe(true, Text(second));
        Tools(revit).Should().Equal("query_elements", "query_elements", "execute_batch");
        using JsonDocument doc = JsonDocument.Parse(Text(second));
        doc.RootElement.GetProperty("data").GetProperty("replayed").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("data").GetProperty("data").GetProperty("read").GetProperty("rows").GetInt32().Should().Be(3);
        model.Applied.Should().Be(3);
    }

    [Fact]
    public async Task A_model_change_between_the_read_and_the_write_is_refused_by_the_add_in_and_nothing_is_applied()
    {
        var model = new FakeModel(walls: 3) { ChangeAfterRead = true };
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.StaleModelVersion);
        revit.Calls.Single(c => c.Tool == "execute_batch").Arguments.GetProperty("modelVersion").GetString().Should().Be("doc1.e.1");
        model.Applied.Should().Be(0);
    }

    [Fact]
    public async Task A_model_version_given_by_the_ai_that_differs_from_the_read_is_refused_before_writing()
    {
        var model = new FakeModel(walls: 3);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);
        Dictionary<string, object?> arguments = Parse(S5Arguments);
        arguments["modelVersion"] = "doc1.e.0";

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, arguments, cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.StaleModelVersion);
        revit.Calls.Select(c => c.Tool).Should().Equal("query_elements");
    }

    [Fact]
    public async Task One_batch_with_a_read_of_many_pages_counts_once_in_the_circuit_breaker()
    {
        var model = new FakeModel(walls: 10, pageSize: 1);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions, breaker: new CircuitBreaker(new CircuitBreakerSettings(MaxCallsPerMinute: 3)));

        CallToolResult batch = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);

        batch.IsError.Should().NotBe(true, Text(batch));
        revit.Calls.Count(c => c.Tool == "query_elements").Should().Be(10);

        // The batch was call 1 of the minute: calls 2 and 3 pass, call 4 is over the limit of 3.
        for (int i = 0; i < 2; i++)
        {
            CallToolResult direct = await fixture.Client.CallToolAsync("query_elements", Parse("{\"fields\":[],\"limit\":" + (i + 1) + "}"), cancellationToken: TestContext.Current.CancellationToken);
            direct.IsError.Should().NotBe(true, Text(direct));
        }

        CallToolResult refused = await fixture.Client.CallToolAsync("query_elements", Parse("{\"fields\":[],\"limit\":9}"), cancellationToken: TestContext.Current.CancellationToken);
        ErrorCode(refused).Should().Be(ErrorCodes.CircuitOpen);
    }

    [Fact]
    public async Task Zero_rows_give_chain_no_rows_and_the_host_receives_no_write()
    {
        var model = new FakeModel(walls: 0);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(S5Arguments), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ChainNoRows);
        Text(result).Should().Contain("read step 1 (query_elements)").And.Contain("Nothing was changed");
        revit.Calls.Select(c => c.Tool).Should().Equal("query_elements");
    }

    [Fact]
    public async Task A_masked_value_copied_from_the_read_is_refused_before_anything_reaches_revit()
    {
        var model = new FakeModel(walls: 2) { Comment = Aliases.MaskPrefix + "4]" };
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);
        Dictionary<string, object?> arguments = Parse(S5Arguments.Replace("\"value\": \"Revu\"", "\"value\": \"$item.comment\"", StringComparison.Ordinal));

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, arguments, cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        Text(result).Should().Contain("masked").And.Contain("Operation 1 (set_parameters)");
        revit.Calls.Select(c => c.Tool).Should().Equal("query_elements");
    }

    public static TheoryData<string, string> RefusedBatches() => new()
    {
        { """{ "read": { "steps": [ { "tool": "query_elements", "arguments": {} } ] }, "operations": [ { "tool": "execute_csharp", "arguments": { "code": "x" } } ] }""", "script" },
        { """{ "read": { "steps": [ { "tool": "query_elements", "arguments": {} } ] }, "operations": [ { "tool": "read_chain", "arguments": {} } ] }""", "read_chain" },
        { """{ "read": { "steps": [ { "tool": "query_elements", "arguments": {} } ] }, "operations": [ { "tool": "execute_batch", "arguments": {} } ] }""", "nested batch" },
        { """{ "read": { "steps": [ { "tool": "set_parameters", "arguments": {} } ] }, "operations": [ { "tool": "create_level", "arguments": { "name": "x", "elevation": 1 } } ] }""", "write tool in read" },
        { """{ "read": { "steps": [] }, "operations": [ { "tool": "create_level", "arguments": { "name": "x", "elevation": 1 } } ] }""", "no read step" },
        { """{ "read": { "steps": [ { "tool": "query_elements", "arguments": {} } ], "extra": 1 }, "operations": [ { "tool": "create_level", "arguments": { "name": "x", "elevation": 1 } } ] }""", "unknown member of read" },
        { """{ "operations": [ { "tool": "set_parameters", "forEach": "$read.1.data.items", "arguments": {} } ] }""", "forEach without read" },
        { """{ "operations": [ { "tool": "set_parameters", "arguments": { "changes": { "forEach": "$read.1.data.items", "item": { "id": 1 } } } } ] }""", "builder without read" },
        { """{ "operations": [ { "tool": "delete_elements", "arguments": { "ids": "$read.1.data.items[*].element.id" } } ] }""", "$read without read" },
        { """{ "operations": [ { "tool": "delete_elements", "arguments": { "ids": ["$item.element.id"] } } ] }""", "$item without read" },
    };

    [Theory]
    [MemberData(nameof(RefusedBatches))]
    public async Task Refused_batches_make_no_call_to_revit(string arguments, string reason)
    {
        var model = new FakeModel(walls: 3);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(arguments), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments, reason + ": " + Text(result));
        revit.Calls.Should().BeEmpty("{0} is refused before any call", reason);
    }

    [Fact]
    public async Task A_batch_without_read_produces_exactly_the_request_it_produced_before()
    {
        var model = new FakeModel(walls: 3);
        await using var revit = new FakeRevitHost(_sessions, model.Respond);
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);
        const string Plain = """{"operations":[{"tool":"create_level","arguments":{"name":"L $1 \\$2.x","elevation":3}},{"tool":"set_parameters","arguments":{"changes":[{"id":"$1.created[0].id","parameter":"Name","value":"$items"}]}}],"idempotencyKey":"k-1"}""";

        CallToolResult result = await fixture.Client.CallToolAsync(ExecuteBatchTool.Name, Parse(Plain), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        revit.Calls.Single().Arguments.GetRawText().Should().Be(Plain);
        Text(result).Should().NotContain("\"read\"");
    }

    [Fact]
    public void No_request_of_the_catalog_has_an_argument_object_made_only_of_foreach_and_item()
    {
        var catalog = new McpToolCatalog();
        var found = new List<string>();
        foreach (Tool tool in catalog.Tools)
        {
            Walk(tool.Name, tool.InputSchema, found);
        }

        found.Should().BeEmpty("the array builder (forEach and item) of execute_batch and must not be confused with a real argument");

        static void Walk(string path, JsonElement schema, List<string> found)
        {
            if (schema.ValueKind == JsonValueKind.Object)
            {
                if (schema.TryGetProperty("properties", out JsonElement properties) && properties.ValueKind == JsonValueKind.Object)
                {
                    string[] names = [.. properties.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];
                    if (names.SequenceEqual(["forEach", "item"]))
                    {
                        found.Add(path);
                    }
                }

                foreach (JsonProperty property in schema.EnumerateObject())
                {
                    Walk(path + "." + property.Name, property.Value, found);
                }
            }
            else if (schema.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in schema.EnumerateArray())
                {
                    Walk(path + "[]", item, found);
                }
            }
        }
    }

    [Fact]
    public void The_maximum_of_set_parameters_changes_comes_from_its_schema()
    {
        var catalog = new McpToolCatalog();
        var prefix = new BatchReadPrefix(catalog, new ReadChainRunner(catalog, EgressFilter.ForServer(), BimproxyLimits.Default), BimproxyLimits.Default);

        prefix.MaxItems("set_parameters", ["changes"]).Should().Be(500);
        prefix.MaxItems("set_parameters", ["changes", "[]", "id"]).Should().BeNull();
        prefix.MaxItems("no_such_tool", ["changes"]).Should().BeNull();
    }

    [Fact]
    public async Task A_set_parameters_call_over_500_changes_still_reaches_the_add_in_check_unchanged()
    {
        // The schema bound only advertises the limit: the server enforces no maxItems, so the call reaches the add-in as
        // before and its own check answers with the same code as before the bound was declared.
        await using var revit = new FakeRevitHost(_sessions, call => new EgressFilter(PrivacyLevel.Protected, new AliasTable()).Failure(
            Refusal(call.Arguments.Deserialize(ContractsJsonContext.Default.SetParametersRequest)?.Changes),
            call.CallId));
        await using Fixture fixture = await Fixture.CreateAsync(_sessions);
        var changes = Enumerable.Range(1, 501).Select(i => new Dictionary<string, object?> { ["id"] = i, ["parameter"] = "Comments", ["value"] = "x" }).ToArray();

        CallToolResult result = await fixture.Client.CallToolAsync(
            "set_parameters",
            new Dictionary<string, object?> { ["changes"] = changes, ["idempotencyKey"] = "over-500" },
            cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        revit.Calls.Single(c => c.Tool == "set_parameters").Arguments.GetProperty("changes").GetArrayLength().Should().Be(501);

        static BimproxyException Refusal(IReadOnlyList<BIMproxy.Contracts.Tools.Elements.ParameterChangeInput>? entries)
        {
            try
            {
                BIMproxy.Core.Writes.ParameterWriteConverter.ValidateRequestEntries(entries);
                return new BimproxyException(ErrorCodes.InternalError, "not refused", "none");
            }
            catch (BimproxyException ex)
            {
                return ex;
            }
        }
    }

    // ---- fake model ----

    /// <summary>A fake model of walls: query_elements pages them, execute_batch checks the model version and applies set_parameters.</summary>
    private sealed class FakeModel(int walls, int pageSize = PageSize)
    {
        private int _applied;

        public string Version { get; set; } = "doc1.e.1";

        public bool RequireConfirmation { get; init; }

        public bool ChangeAfterRead { get; init; }

        public bool FullResult { get; init; }

        public string Comment { get; init; } = "WALL_COMMENT";

        public int Applied => Volatile.Read(ref _applied);

        public long LastResponseChars { get; private set; }

        public ToolCallResult Respond(ToolCallParams call)
        {
            if (call.Tool == "query_elements")
            {
                return Query(call);
            }

            if (call.Tool != "execute_batch")
            {
                return Envelope("{\"items\":[],\"totalCount\":0}");
            }

            var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
            JsonElement arguments = call.Arguments;
            if (arguments.TryGetProperty("modelVersion", out JsonElement version) && version.GetString() != Version)
            {
                return egress.Failure(
                    new BimproxyException(ErrorCodes.StaleModelVersion, "The model changed since your last read.", "Read again.", ErrorDetails.Technical()),
                    call.CallId);
            }

            bool dryRun = arguments.TryGetProperty("dryRun", out JsonElement dry) && dry.ValueKind == JsonValueKind.True;
            bool confirmed = arguments.TryGetProperty("confirm", out JsonElement confirm) && confirm.ValueKind == JsonValueKind.True;
            long[] ids = [.. arguments.GetProperty("operations").EnumerateArray()
                .SelectMany(o => o.GetProperty("arguments").TryGetProperty("changes", out JsonElement changes) ? changes.EnumerateArray() : Enumerable.Empty<JsonElement>())
                .Select(c => c.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0)];
            if (RequireConfirmation && !confirmed && !dryRun)
            {
                return egress.Failure(
                    new BimproxyException(
                        ErrorCodes.ConfirmationRequired,
                        "This batch modifies many elements.",
                        "Ask the user to confirm, then retry with confirm: true.",
                        ErrorDetails.Technical(
                            ("summary", "Execute batch."),
                            ("createCount", "0"),
                            ("modifyCount", ids.Length.ToString(CultureInfo.InvariantCulture)),
                            ("deleteCount", "0"),
                            ("reversible", "true"),
                            ("effectiveRisk", "write"))),
                    call.CallId);
            }

            if (!dryRun)
            {
                Interlocked.Add(ref _applied, ids.Length);
                Version = "doc1.e.9";
            }

            ToolCallResult result = egress.Success(BatchResponse(arguments, ids, dryRun), ContractsJsonContext.Default.ToolResponseWriteResultExecuteBatchResult);
            LastResponseChars = result.Content[0].Text!.Length;
            return result;
        }

        private ToolCallResult Query(ToolCallParams call)
        {
            int start = call.Arguments.TryGetProperty("cursor", out JsonElement cursor)
                ? (int.Parse(cursor.GetString()!.AsSpan(1), CultureInfo.InvariantCulture) - 1) * pageSize
                : 0;
            int end = Math.Min(walls, start + pageSize);
            var items = new StringBuilder();
            for (int i = start; i < end; i++)
            {
                items.Append(items.Length == 0 ? string.Empty : ",")
                    .Append("{\"element\":{\"id\":").Append(100_001 + i).Append("},\"name\":\"WALL_").Append(i)
                    .Append("\",\"comment\":").Append(JsonSerializer.Serialize(Comment)).Append('}');
            }

            string next = end < walls ? ",\"nextCursor\":\"p" + ((end / pageSize) + 1).ToString(CultureInfo.InvariantCulture) + "\"" : string.Empty;
            ToolCallResult result = Envelope("{\"items\":[" + items + "],\"totalCount\":" + walls + next + "}", Version);
            if (ChangeAfterRead && end >= walls)
            {
                Version = "doc1.e.2";
            }

            return result;
        }

        private ToolResponse<WriteResult<ExecuteBatchResult>> BatchResponse(JsonElement arguments, long[] ids, bool dryRun)
        {
            static ElementRef Ref(long id) => new(id, "e3e052f9-0156-11d5-9301-0000863f27ad-" + id.ToString("x8", CultureInfo.InvariantCulture));

            var steps = new List<ExecuteBatchStepResult>();
            int step = 0;
            foreach (JsonElement operation in arguments.GetProperty("operations").EnumerateArray())
            {
                step++;
                ElementRef[] modified = FullResult && operation.GetProperty("arguments").TryGetProperty("changes", out JsonElement changes)
                    ? [.. changes.EnumerateArray().Select(c => Ref(c.GetProperty("id").GetInt64()))]
                    : [];
                steps.Add(new ExecuteBatchStepResult(step, operation.GetProperty("tool").GetString()!, "Set parameters.", [], modified, [], modified.Length));
            }

            ElementRef[] all = FullResult ? [.. ids.Select(Ref)] : [];
            ValueChange[] valueChanges = FullResult
                ? [.. ids.Take(200).Select(id => new ValueChange(id, "ALL_MODEL_INSTANCE_COMMENTS", null, ParameterData.FromText(new ModelText("Revu", false, DataClass.FreeText))))]
                : [];
            return new ToolResponse<WriteResult<ExecuteBatchResult>>(
                new WriteResult<ExecuteBatchResult>(
                    new ExecuteBatchResult(steps.Count, steps),
                    DryRun: dryRun,
                    Summary: "Execute batch of " + steps.Count + " operation(s).",
                    Created: [],
                    Modified: all,
                    Deleted: [],
                    Changes: valueChanges,
                    TotalChanges: ids.Length,
                    Undo: UndoAvailability.Unavailable(UndoUnavailableReasons.NoChanges)),
                new DocumentRef("doc1", new ModelText("Fake.rvt", false, DataClass.FilePath, Aliases.File), true),
                Version,
                UnitsInfo.MetresProject,
                ExecuteBatchTool.Descriptor.UntrustedFields,
                []);
        }
    }

    private static ToolCallResult Envelope(string data, string modelVersion = "doc1.e.1") =>
        new(
            [BIMproxy.Contracts.Ipc.ContentBlock.FromText(
                "{\"data\":" + data + ",\"document\":{\"documentId\":\"doc1\",\"title\":\"FILE_1\",\"isActive\":true},\"modelVersion\":\"" + modelVersion +
                "\",\"untrustedFields\":[\"data.items[].name\"],\"warnings\":[],\"privacy\":\"protected\"}")],
            IsError: false);

    // ---- helpers ----

    private static Dictionary<string, object?> Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    private static string[] Tools(FakeRevitHost revit) => [.. revit.Calls.Select(c => c.Tool).Where(t => t != "list_documents")];

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static string? ErrorCode(CallToolResult result)
    {
        result.IsError.Should().BeTrue(Text(result));
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private sealed class ImmediateProgress(Action<ProgressNotificationValue> onReport) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value) => onReport(value);
    }

    /// <summary>Forwards what the server writes and records, in order, the progress value of each progress notification.</summary>
    private sealed class ProgressTap(Stream inner) : Stream
    {
        private readonly Lock _gate = new();
        private readonly List<float> _values = [];
        private readonly StringBuilder _pending = new();

        public IReadOnlyCollection<float> Values
        {
            get
            {
                lock (_gate)
                {
                    return [.. _values];
                }
            }
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Record(buffer);
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Record(buffer.Span);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        private void Record(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                _pending.Append(Encoding.UTF8.GetString(bytes));
                string text = _pending.ToString();
                int newline;
                while ((newline = text.IndexOf('\n', StringComparison.Ordinal)) >= 0)
                {
                    TryRecordLine(text[..newline]);
                    text = text[(newline + 1)..];
                }

                _pending.Clear().Append(text);
            }
        }

        private void TryRecordLine(string line)
        {
            if (!line.Contains("notifications/progress", StringComparison.Ordinal))
            {
                return;
            }

            using JsonDocument doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("params", out JsonElement p) && p.TryGetProperty("progress", out JsonElement value))
            {
                _values.Add(value.GetSingle());
            }
        }
    }

    /// <summary>An in-process MCP server with chosen circuit breaker and elicitation, against the fake Revit of the test.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly RevitGateway _gateway;
        private readonly McpServer _server;
        private readonly Task _serverRun;
        private readonly CancellationTokenSource _stop;
        private readonly StreamServerTransport _serverTransport;
        private readonly ProgressTap _sentProgress;

        private Fixture(McpClient client, McpServer server, Task serverRun, CancellationTokenSource stop, StreamServerTransport serverTransport, RevitGateway gateway, ProgressTap sentProgress)
        {
            _sentProgress = sentProgress;
            Client = client;
            _server = server;
            _serverRun = serverRun;
            _stop = stop;
            _serverTransport = serverTransport;
            _gateway = gateway;
        }

        public McpClient Client { get; }

        /// <summary>The progress values of the notifications the server wrote to the client, in the order of the wire.</summary>
        public IReadOnlyCollection<float> SentProgress => _sentProgress.Values;

        public static async Task<Fixture> CreateAsync(
            string sessionsDirectory,
            CircuitBreaker? breaker = null,
            Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicit = null)
        {
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            BimproxyLimits limits = BimproxyLimits.Default;
            var catalog = new McpToolCatalog();
            EgressFilter egress = EgressFilter.ForServer();
            var gateway = new RevitGateway(new SessionStore(sessionsDirectory), limits, egress, NullLogger<RevitGateway>.Instance);
            var serverTools = new ServerToolExecutor(catalog, egress, gateway);
            var bridge = new ToolCallBridge(catalog, gateway, serverTools, limits, egress, circuitBreaker: breaker);
            McpServerOptions options = BimproxyMcpServer.CreateOptions(catalog, new SessionToolsetRegistry(), bridge);

            var sentProgress = new ProgressTap(serverToClient.Writer.AsStream());
            var serverTransport = new StreamServerTransport(clientToServer.Reader.AsStream(), sentProgress);
            McpServer server = McpServer.Create(serverTransport, options, NullLoggerFactory.Instance);
            var stop = new CancellationTokenSource();
            Task serverRun = server.RunAsync(stop.Token);
            var clientTransport = new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance);
            McpClientOptions? clientOptions = elicit is null
                ? null
                : new McpClientOptions { Handlers = new McpClientHandlers { ElicitationHandler = elicit } };
            McpClient client = await McpClient.CreateAsync(clientTransport, clientOptions, cancellationToken: TestContext.Current.CancellationToken);
            return new Fixture(client, server, serverRun, stop, serverTransport, gateway, sentProgress);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _stop.CancelAsync();
            try
            {
                await _serverRun;
            }
            catch (OperationCanceledException)
            {
                // Expected when shutting down the in-process test server.
            }

            await _server.DisposeAsync();
            await _serverTransport.DisposeAsync();
            _stop.Dispose();
            _gateway.Dispose();
        }
    }
}
