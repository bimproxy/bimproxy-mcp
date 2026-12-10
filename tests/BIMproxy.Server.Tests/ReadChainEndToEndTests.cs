// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core;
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
/// <c>read_chain</c> (ADR 0030) through a real MCP client and server against a fake Revit host: success with cursor following
/// and a join, every refusal, caps, ids splitting, model change, cancellation and timeout, anonymization of the result,
/// the chain id and definition sent for the journal, progress, and the circuit breaker counting the chain once (not its inner calls).
/// </summary>
public sealed class ReadChainEndToEndTests : IAsyncLifetime
{
    private const string LevelsPage2Cursor = "raw-levels-p2";

    private const string JoinReturn =
        "{\"from\":\"$2.data.items\",\"join\":[{\"from\":\"$1.data.items\",\"on\":\"levelId\",\"equals\":\"element.id\",\"as\":\"level\"}]," +
        "\"groupBy\":[\"level.name\"],\"count\":true}";

    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (string directory in new[] { _sessions, _logs })
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Read_chain_is_a_core_read_only_tool_of_the_real_server()
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using McpClient client = await StartServerProcessAsync();

        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Tool chain = tools.Single(t => t.Name == "read_chain").ProtocolTool;
        chain.Annotations!.ReadOnlyHint.Should().BeTrue();
        chain.Annotations.IdempotentHint.Should().BeTrue();
        chain.Annotations.DestructiveHint.Should().BeFalse();
        client.ServerInstructions.Should().Contain("read_chain");

        CallToolResult result = await client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        JsonElement groups = doc.RootElement.GetProperty("data").GetProperty("groups");
        groups.GetArrayLength().Should().Be(2);
        revit.Calls.Should().HaveCount(3, "two pages of levels, then one query");
    }

    [Fact]
    public async Task A_chain_follows_cursors_joins_and_returns_only_the_result()
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        JsonElement root = doc.RootElement;
        JsonElement data = root.GetProperty("data");
        data.GetProperty("total").GetInt32().Should().Be(2);
        JsonElement[] groups = [.. data.GetProperty("groups").EnumerateArray()];
        groups[0].GetProperty("key").GetProperty("level").GetProperty("name").GetString().Should().Be("Level 0");
        groups[0].GetProperty("count").GetInt32().Should().Be(1);
        groups[1].GetProperty("key").GetProperty("level").GetProperty("name").GetString().Should().Be("Level 1");
        groups[1].GetProperty("count").GetInt32().Should().Be(2);
        root.GetProperty("modelVersion").GetString().Should().Be("doc1.e.1");
        root.GetProperty("privacy").GetString().Should().Be("protected", "the stamp of the inner responses, not the server's own level");
        root.GetProperty("document").GetProperty("documentId").GetString().Should().Be("doc1");
        root.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString())
            .Should().Contain(["data.groups[].key.level.name", "document.title"]);
        Text(result).Should().NotContain("Wall 3", "rows that were only counted never reach the AI");

        ToolCallParams[] calls = [.. revit.Calls];
        calls.Select(c => c.Tool).Should().Equal("list_levels", "list_levels", "query_elements");
        calls[0].Arguments.TryGetProperty("cursor", out _).Should().BeFalse();
        calls[1].Arguments.GetProperty("cursor").GetString().Should().Be(LevelsPage2Cursor, "the server followed nextCursor and unwrapped its own bound cursor");
        calls.Select(c => c.ChainId).Distinct().Should().ContainSingle().Which.Should().HaveLength(32);
        calls.Select(c => c.ChainStep).Should().Equal(1, 1, 2);
        calls.Select(c => c.CallId).Distinct().Should().HaveCount(3, "each inner call is journaled as its own call");
        calls[0].ChainDefinition.Should().NotBeNull();
        using (JsonDocument definition = JsonDocument.Parse(calls[0].ChainDefinition!))
        {
            definition.RootElement.GetProperty("steps").GetArrayLength().Should().Be(2);
            definition.RootElement.GetProperty("return").GetProperty("from").GetString().Should().Be("$2.data.items");
        }

        calls[0].ChainDefinition.Should().NotContain("Level 0", "the definition never holds results");
        calls.Skip(1).Should().OnlyContain(c => c.ChainDefinition == null, "the definition is journaled once, with the first inner call");
    }

    [Fact]
    public async Task Other_calls_carry_no_chain_fields()
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true);
        ToolCallParams call = revit.Calls.Single();
        call.ChainId.Should().BeNull();
        call.ChainStep.Should().BeNull();
        call.ChainDefinition.Should().BeNull();
    }

    public static TheoryData<string, string> RefusedSteps() => new()
    {
        { "create_level", "write" },
        { "delete_elements", "destructive" },
        { "capture_view", "view" },
        { "execute_csharp", "script" },
        { "read_chain", "nested chain" },
        { "run_tool", "read gateway" },
        { "run_write_tool", "write gateway" },
        { "execute_batch", "batch" },
        { "describe_tool", "server meta tool" },
        { "drop_database", "unknown tool" },
    };

    [Theory]
    [MemberData(nameof(RefusedSteps))]
    public async Task Steps_that_are_not_reads_in_revit_are_refused_before_any_call(string tool, string reason)
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain([Step("list_levels", "{}"), Step(tool, "{}")], "{\"from\":\"$1.data.items\",\"count\":true}"),
            cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments, reason);
        revit.Calls.Should().BeEmpty("a refused chain makes no inner call ({0})", reason);
    }

    public static TheoryData<string, string> InvalidChains() => new()
    {
        { "{\"steps\":[],\"return\":{\"from\":\"$1.data.items\",\"count\":true}}", "no step" },
        { "{\"steps\":[" + string.Join(",", Enumerable.Repeat("{\"tool\":\"list_levels\",\"arguments\":{}}", 11)) + "],\"return\":{\"from\":\"$1.data.items\",\"count\":true}}", "11 steps" },
        { "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{\"cursor\":\"abc\"}}],\"return\":{\"from\":\"$1.data.items\",\"count\":true}}", "per-step cursor" },
        { "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{}}]}", "no return clause" },
        { "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{}}],\"return\":{\"from\":\"$1.data.items\",\"function\":\"x\"}}", "unknown member of return" },
        { "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{}}],\"return\":{\"from\":\"$2.data.items\",\"count\":true}}", "return refers to a missing step" },
        { "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{\"limit\":\"$2.data.totalCount\"}}],\"return\":{\"from\":\"$1.data.items\",\"count\":true}}", "forward reference" },
        { "{\"steps\":[{\"tool\":\"list_levels\",\"arguments\":{}}],\"return\":{\"from\":\"$1.data.items\",\"count\":true},\"extra\":1}", "unknown property" },
    };

    [Theory]
    [MemberData(nameof(InvalidChains))]
    public async Task Invalid_chains_are_refused_with_invalid_arguments(string arguments, string reason)
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", Parse(arguments), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments, reason + ": " + Text(result));
    }

    [Fact]
    public async Task The_example_of_the_description_runs_as_sent_by_a_client_reading_the_advertised_schema()
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        // A client builds the arguments from the advertised schema: 'return' must be declared an object, or it is sent as text.
        IList<McpClientTool> tools = await fixture.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Tool chain = tools.Single(t => t.Name == "read_chain").ProtocolTool;
        JsonElement properties = chain.InputSchema.GetProperty("properties");
        properties.GetProperty("return").GetProperty("type").GetString().Should().Be("object");
        properties.GetProperty("steps").GetProperty("type").GetString().Should().Be("array");

        string description = chain.Description!;
        int start = description.IndexOf("Example: ", StringComparison.Ordinal);
        start.Should().BePositive("the description gives an example call");
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(description[(start + "Example: ".Length)..]));
        using JsonDocument example = JsonDocument.ParseValue(ref reader);
        Dictionary<string, object?> arguments = example.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", arguments, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        JsonElement[] groups = [.. doc.RootElement.GetProperty("data").GetProperty("groups").EnumerateArray()];
        groups.Select(g => g.GetProperty("count").GetInt32()).Should().Equal(1, 2);
        revit.Calls.Select(c => c.Tool).Should().Equal("query_elements");
    }

    [Fact]
    public async Task A_return_clause_sent_as_a_string_is_refused_with_a_hint()
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);
        Dictionary<string, object?> arguments = Chain([Step("list_levels", "{}")], "{\"from\":\"$1.data.items\",\"count\":true}");
        arguments["return"] = "{\"from\":\"$1.data.items\",\"count\":true}";

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", arguments, cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        JsonElement error = doc.RootElement.GetProperty("error");
        error.GetProperty("message").GetString().Should().Contain("got a string");
        error.GetProperty("hint").GetString().Should().Contain("JSON object, not as text");
        revit.Calls.Should().BeEmpty("the clause is checked before any inner call");
    }

    [Fact]
    public async Task Read_chain_cannot_be_reached_through_the_read_gateway()
    {
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(
            "run_tool",
            new Dictionary<string, object?> { ["tool"] = "read_chain", ["arguments"] = JoinChain() },
            cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        Text(result).Should().Contain("directly");
    }

    [Fact]
    public async Task Ids_are_split_to_the_maximum_of_the_tool_and_merged()
    {
        await using var revit = new FakeRevitHost(_sessions, call =>
        {
            if (call.Tool == "query_elements")
            {
                return Envelope("{\"items\":[" + string.Join(",", Enumerable.Range(1, 450).Select(i => "{\"element\":{\"id\":" + i + "}}")) + "],\"totalCount\":450}");
            }

            // get_element: one element per requested id.
            long[] ids = [.. call.Arguments.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64())];
            return Envelope("{\"elements\":[" + string.Join(",", ids.Select(i => "{\"element\":{\"id\":" + i + "},\"isElementType\":" + (i % 3 == 0 ? "true" : "false") + "}")) + "],\"notFound\":[]}");
        });
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain(
                [Step("query_elements", "{\"fields\":[]}"), Step("get_element", "{\"ids\":\"$1.data.items[*].element.id\"}")],
                "{\"from\":\"$2.data.elements\",\"where\":[{\"field\":\"isElementType\",\"op\":\"eq\",\"value\":true}],\"count\":true}"),
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        doc.RootElement.GetProperty("data").GetProperty("count").GetInt32().Should().Be(150);
        ToolCallParams[] gets = [.. revit.Calls.Where(c => c.Tool == "get_element")];
        gets.Select(c => c.Arguments.GetProperty("ids").GetArrayLength()).Should().Equal(200, 200, 50);
        gets.Should().OnlyContain(c => c.ChainStep == 2);
    }

    [Fact]
    public async Task A_chain_makes_at_most_100_inner_calls()
    {
        int calls = 0;
        await using var revit = new FakeRevitHost(_sessions, call =>
        {
            // A list that never ends: every page names the next one.
            int page = Interlocked.Increment(ref calls);
            return Envelope("{\"items\":[{\"element\":{\"id\":" + page + "},\"name\":\"L\"}],\"totalCount\":1000,\"nextCursor\":\"p" + page + "\"}");
        });
        // The default breaker: the chain's own cap stops it, not the breaker, which does not count inner calls.
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain([Step("list_levels", "{}")], "{\"from\":\"$1.data.items\",\"count\":true}"),
            cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.LimitExceeded);
        Text(result).Should().Contain("at most 100").And.NotContain(ErrorCodes.CircuitOpen);
        revit.Calls.Should().HaveCount(BimproxyLimits.MaxChainInnerCalls);
    }

    [Fact]
    public async Task A_step_with_more_than_20000_items_is_refused()
    {
        await using var revit = new FakeRevitHost(_sessions, _ =>
            Envelope("{\"items\":[" + string.Join(",", Enumerable.Range(1, BimproxyLimits.MaxChainItemsPerStep + 1).Select(i => "{\"element\":{\"id\":" + i + "}}")) + "],\"totalCount\":20001}"));
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions, limits: BimproxyLimits.Default with { MaxResponseChars = 10_000_000, ResponseBudgetChars = 10_000_000 });

        CallToolResult result = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain([Step("query_elements", "{\"fields\":[]}")], "{\"from\":\"$1.data.items\",\"count\":true}"),
            cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.LimitExceeded);
        Text(result).Should().Contain("20000");
    }

    [Fact]
    public async Task A_result_over_the_response_limit_is_refused_with_a_chain_hint()
    {
        // Ten small items with the same key: a self-join gives 100 rows, far more text than the inner responses.
        await using var revit = new FakeRevitHost(_sessions, _ =>
            Envelope("{\"items\":[" + string.Join(",", Enumerable.Range(1, 10).Select(i => "{\"element\":{\"id\":" + i + "},\"k\":1}")) + "],\"totalCount\":10}"));
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions, limits: BimproxyLimits.Default with { MaxResponseChars = 2_000, ResponseBudgetChars = 2_000 });

        CallToolResult result = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain(
                [Step("query_elements", "{\"fields\":[]}")],
                "{\"from\":\"$1.data.items\",\"join\":[{\"from\":\"$1.data.items\",\"on\":\"k\",\"equals\":\"k\",\"as\":\"other\"}]}"),
            cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.LimitExceeded);
        Text(result).Should().Contain("Return less").And.Contain("group and count");
    }

    [Fact]
    public async Task A_model_change_between_two_inner_calls_fails_the_chain()
    {
        await using var revit = new FakeRevitHost(_sessions, call =>
            call.Tool == "query_elements"
                ? Envelope("{\"items\":[],\"totalCount\":0}", modelVersion: "doc1.e.2")
                : LevelsAndWalls(call));
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ModelChangedDuringChain);
        Text(result).Should().Contain("Run the same read_chain again");
    }

    [Fact]
    public async Task A_change_of_privacy_level_between_two_inner_calls_fails_the_chain()
    {
        await using var revit = new FakeRevitHost(_sessions, call =>
            call.Tool == "query_elements"
                ? Envelope("{\"items\":[],\"totalCount\":0}", privacy: "open")
                : LevelsAndWalls(call));
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ModelChangedDuringChain);
    }

    [Fact]
    public async Task An_inner_error_is_returned_with_the_step_that_failed()
    {
        await using var revit = new FakeRevitHost(_sessions, call =>
            call.Tool == "query_elements"
                ? EgressFilter.ForServer().Error(new ToolError(ErrorCodes.RevitBusy, "Revit is busy.", "Retry later.", null, call.CallId))
                : LevelsAndWalls(call));
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.RevitBusy);
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        JsonElement details = doc.RootElement.GetProperty("error").GetProperty("details");
        details.GetProperty("chainStep").GetString().Should().Be("2");
        details.GetProperty("chainTool").GetString().Should().Be("query_elements");
    }

    [Fact]
    public async Task A_chain_of_100_inner_calls_counts_once_in_the_circuit_breaker()
    {
        // ADR 0030: a list of exactly 100 pages, followed by the server in one chain.
        int pages = 0;
        await using var revit = new FakeRevitHost(_sessions, call =>
        {
            if (call.Tool != "list_levels")
            {
                return LevelsAndWalls(call);
            }

            int page = Interlocked.Increment(ref pages);
            string next = page < BimproxyLimits.MaxChainInnerCalls ? ",\"nextCursor\":\"p" + page + "\"" : string.Empty;
            return Envelope("{\"items\":[{\"element\":{\"id\":" + page + "},\"name\":\"L\"}],\"totalCount\":100" + next + "}");
        });
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions, breaker: new CircuitBreaker(new CircuitBreakerSettings(MaxCallsPerMinute: 3)));

        CallToolResult chain = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain([Step("list_levels", "{}")], "{\"from\":\"$1.data.items\",\"count\":true}"),
            cancellationToken: TestContext.Current.CancellationToken);

        chain.IsError.Should().NotBe(true, Text(chain));
        revit.Calls.Count(c => c.Tool == "list_levels").Should().Be(BimproxyLimits.MaxChainInnerCalls);

        // The chain was call 1 of the minute: calls 2 and 3 pass, call 4 is over the limit of 3.
        for (int i = 0; i < 2; i++)
        {
            CallToolResult direct = await fixture.Client.CallToolAsync("query_elements", Parse("{\"fields\":[],\"limit\":" + (i + 1) + "}"), cancellationToken: TestContext.Current.CancellationToken);
            direct.IsError.Should().NotBe(true, Text(direct));
        }

        CallToolResult refused = await fixture.Client.CallToolAsync("query_elements", Parse("{\"fields\":[],\"limit\":9}"), cancellationToken: TestContext.Current.CancellationToken);
        ErrorCode(refused).Should().Be(ErrorCodes.CircuitOpen);
        Text(refused).Should().Contain(CircuitBreakerTrip.RateLimitExceededCode).And.Contain("(4 in 60 s)");
    }

    [Fact]
    public async Task Separate_calls_still_trip_the_breaker_on_the_121st_call_of_the_minute()
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        for (int i = 0; i < CircuitBreakerSettings.DefaultMaxCallsPerMinute; i++)
        {
            CallToolResult allowed = await fixture.Client.CallToolAsync("query_elements", Parse("{\"fields\":[],\"limit\":" + (i + 1) + "}"), cancellationToken: TestContext.Current.CancellationToken);
            allowed.IsError.Should().NotBe(true, Text(allowed));
        }

        CallToolResult refused = await fixture.Client.CallToolAsync("query_elements", Parse("{\"fields\":[],\"limit\":999}"), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(refused).Should().Be(ErrorCodes.CircuitOpen);
        Text(refused).Should().Contain(CircuitBreakerTrip.RateLimitExceededCode).And.Contain("(121 in 60 s)");
    }

    [Fact]
    public async Task Repeated_identical_chains_still_trip_the_breaker()
    {
        await using var revit = new FakeRevitHost(_sessions, LevelsAndWalls);
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        for (int i = 1; i < CircuitBreakerSettings.DefaultMaxIdenticalCallsInWindow; i++)
        {
            CallToolResult allowed = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);
            allowed.IsError.Should().NotBe(true, Text(allowed));
        }

        CallToolResult refused = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(refused).Should().Be(ErrorCodes.CircuitOpen);
        Text(refused).Should().Contain(CircuitBreakerTrip.RepeatedIdenticalCallsCode).And.Contain("read_chain");
    }

    [Fact]
    public async Task An_inner_call_is_refused_when_the_circuit_opens_during_the_chain()
    {
        var breaker = new CircuitBreaker();
        int seen = 0;
        await using var revit = new FakeRevitHost(_sessions, call =>
        {
            if (call.Tool == "list_levels" && Interlocked.Increment(ref seen) == 1)
            {
                // Another client's failing calls open the circuit while the first inner call runs.
                for (int i = 0; i < CircuitBreakerSettings.DefaultMaxConsecutiveFailures; i++)
                {
                    _ = breaker.RecordOutcome("list_grids", isError: true);
                }
            }

            return LevelsAndWalls(call);
        });
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions, breaker: breaker);

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.CircuitOpen);
        Text(result).Should().Contain("\"chainStep\"");
        revit.Calls.Count(c => c.Tool != "list_documents").Should().Be(1, "the inner call refused by the open circuit never reaches Revit");
    }

    [Fact]
    public async Task An_empty_ids_list_makes_no_call_and_gives_no_row()
    {
        await using var revit = new FakeRevitHost(_sessions, _ => Envelope("{\"items\":[],\"totalCount\":0}"));
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain(
                [Step("query_elements", "{\"fields\":[]}"), Step("get_element", "{\"ids\":\"$1.data.items[*].element.id\"}")],
                "{\"from\":\"$2.data.elements\",\"count\":true}"),
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        doc.RootElement.GetProperty("data").GetProperty("count").GetInt32().Should().Be(0);
        revit.Calls.Select(c => c.Tool).Should().Equal("query_elements");
    }

    [Fact]
    public async Task Progress_is_reported_after_each_inner_call()
    {
        var received = new ConcurrentQueue<float>();
        var twoSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new ImmediateProgress(value =>
        {
            received.Enqueue(value.Progress);
            if (received.Count >= 2)
            {
                twoSeen.TrySetResult();
            }
        });
        await using var revit = new FakeRevitHost(
            _sessions,
            asyncResponder: async (call, _, ct) =>
            {
                if (call.Tool == "query_elements")
                {
                    // The last inner call answers once the client has seen the progress of the first two.
                    await twoSeen.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
                }

                return LevelsAndWalls(call);
            });
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", JoinChain(), progress, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true, Text(result));
        received.Should().Contain([1f, 2f]);
    }

    [Fact]
    public async Task Client_cancellation_stops_the_chain_and_reaches_revit()
    {
        var hostSawCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var revit = new FakeRevitHost(
            _sessions,
            asyncResponder: async (call, _, ct) =>
            {
                if (call.Tool == "query_elements")
                {
                    queryStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        hostSawCancellation.TrySetResult();
                        throw;
                    }
                }

                return LevelsAndWalls(call);
            });
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        Task<CallToolResult> call = fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: callCts.Token).AsTask();
        await queryStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        await callCts.CancelAsync();

        Func<Task> act = () => call;
        await act.Should().ThrowAsync<OperationCanceledException>();
        await hostSawCancellation.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_chain_longer_than_the_long_call_timeout_fails_with_timeout()
    {
        await using var revit = new FakeRevitHost(
            _sessions,
            asyncResponder: async (call, _, ct) =>
            {
                if (call.Tool == "query_elements")
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }

                return LevelsAndWalls(call);
            });
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions, limits: BimproxyLimits.Default with { LongCallTimeout = TimeSpan.FromSeconds(2) });

        CallToolResult result = await fixture.Client.CallToolAsync("read_chain", JoinChain(), cancellationToken: TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.Timeout);
        Text(result).Should().Contain("chain");
    }

    [Theory]
    [InlineData(PrivacyLevel.Protected)]
    [InlineData(PrivacyLevel.Strict)]
    public async Task The_result_holds_only_what_the_add_in_anonymized(PrivacyLevel level)
    {
        // The add-in side: its own egress filter, with the canary project values harvested.
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        _ = table.GetOrAdd("Jean Canari", Aliases.Person);
        var addIn = new EgressFilter(level, table);
        await using var revit = new FakeRevitHost(_sessions, call => call.Tool == "list_levels"
            ? addIn.Success(
                new ToolResponse<Page<LevelInfo>>(
                    new Page<LevelInfo>(
                        [
                            new LevelInfo(new ElementRef(311, "u-311"), new ModelText("Canary Tower ground floor", false, DataClass.Technical), 0, true),
                            new LevelInfo(new ElementRef(694, "u-694"), new ModelText("Office of Jean Canari", false, DataClass.Technical), 3.2, true),
                        ],
                        2,
                        null),
                    new DocumentRef("doc1", new ModelText("Canary Tower.rvt", false, DataClass.FilePath, Aliases.File), true),
                    "doc1.e.1",
                    UnitsInfo.MetresProject,
                    ListLevelsTool.Descriptor.UntrustedFields,
                    []),
                ContractsJsonContext.Default.ToolResponsePageLevelInfo)
            : LevelsAndWalls(call));
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult result = await fixture.Client.CallToolAsync(
            "read_chain",
            Chain([Step("list_levels", "{}")], "{\"from\":\"$1.data.items\",\"where\":[{\"field\":\"elevation\",\"op\":\"gt\",\"value\":1}],\"select\":[\"element.id\",\"name\"]}"),
            cancellationToken: TestContext.Current.CancellationToken);

        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        foreach (string canary in new[] { "Canary", "Canari", "Tower" })
        {
            text.Should().NotContainEquivalentOf(canary);
        }

        using JsonDocument doc = JsonDocument.Parse(text);
        doc.RootElement.GetProperty("privacy").GetString().Should().Be(level == PrivacyLevel.Strict ? "strict" : "protected");
        string name = doc.RootElement.GetProperty("data").GetProperty("rows")[0].GetProperty("name").GetString()!;
        name.Should().Contain("PERSON_1");
        doc.RootElement.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.rows[].name");
    }

    [Fact]
    public async Task Describe_tool_returns_the_output_schema_only_on_demand()
    {
        await using ChainFixture fixture = await ChainFixture.CreateAsync(_sessions);

        CallToolResult plain = await fixture.Client.CallToolAsync("describe_tool", new Dictionary<string, object?> { ["tool"] = "query_elements" }, cancellationToken: TestContext.Current.CancellationToken);
        CallToolResult withSchema = await fixture.Client.CallToolAsync(
            "describe_tool",
            new Dictionary<string, object?> { ["tools"] = new[] { "query_elements", "list_levels" }, ["outputSchema"] = true },
            cancellationToken: TestContext.Current.CancellationToken);

        using (JsonDocument doc = JsonDocument.Parse(Text(plain)))
        {
            doc.RootElement.GetProperty("data").TryGetProperty("outputSchema", out _).Should().BeFalse();
        }

        using (JsonDocument doc = JsonDocument.Parse(Text(withSchema)))
        {
            JsonElement query = doc.RootElement.GetProperty("data")[0].GetProperty("outputSchema");
            JsonElement items = query.GetProperty("properties").GetProperty("items");
            items.GetProperty("items").GetProperty("properties").GetProperty("element").ValueKind.Should().Be(JsonValueKind.Object);
            items.GetProperty("items").GetProperty("properties").GetProperty("name").GetProperty("type").EnumerateArray()
                .Select(t => t.GetString()).Should().Contain("string", "model text is written as a string");
            doc.RootElement.GetProperty("data")[1].GetProperty("outputSchema").GetProperty("properties").TryGetProperty("nextCursor", out _).Should().BeTrue();
        }
    }

    // ---- fake Revit ----

    private static ToolCallResult LevelsAndWalls(ToolCallParams call)
    {
        if (call.Tool == "list_levels")
        {
            bool second = call.Arguments.TryGetProperty("cursor", out JsonElement cursor) && cursor.GetString() == LevelsPage2Cursor;
            return second
                ? Envelope("{\"items\":[{\"element\":{\"id\":694},\"name\":\"Level 1\",\"elevation\":3.2}],\"totalCount\":2}")
                : Envelope("{\"items\":[{\"element\":{\"id\":311},\"name\":\"Level 0\",\"elevation\":0}],\"totalCount\":2,\"nextCursor\":\"" + LevelsPage2Cursor + "\"}");
        }

        return Envelope(
            "{\"items\":[{\"element\":{\"id\":1},\"name\":\"Wall 1\",\"levelId\":311},{\"element\":{\"id\":2},\"name\":\"Wall 2\",\"levelId\":694}," +
            "{\"element\":{\"id\":3},\"name\":\"Wall 3\",\"levelId\":694}],\"totalCount\":3}");
    }

    private static ToolCallResult Envelope(string data, string modelVersion = "doc1.e.1", string privacy = "protected") =>
        new(
            [BIMproxy.Contracts.Ipc.ContentBlock.FromText(
                "{\"data\":" + data + ",\"document\":{\"documentId\":\"doc1\",\"title\":\"FILE_1\",\"isActive\":true},\"modelVersion\":\"" + modelVersion +
                "\",\"untrustedFields\":[\"data.items[].name\"],\"warnings\":[],\"privacy\":\"" + privacy + "\"}")],
            IsError: false);

    // ---- request helpers ----

    private static Dictionary<string, object?> JoinChain() =>
        Chain([Step("list_levels", "{}"), Step("query_elements", "{\"categories\":[\"OST_Walls\"],\"fields\":[\"level\"]}")], JoinReturn);

    private static string Step(string tool, string arguments) => "{\"tool\":\"" + tool + "\",\"arguments\":" + arguments + "}";

    private static Dictionary<string, object?> Chain(string[] steps, string returnClause) =>
        Parse("{\"steps\":[" + string.Join(",", steps) + "],\"return\":" + returnClause + "}");

    private static Dictionary<string, object?> Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static string? ErrorCode(CallToolResult result)
    {
        result.IsError.Should().BeTrue(Text(result));
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private Task<McpClient> StartServerProcessAsync()
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
            },
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }

    private sealed class ImmediateProgress(Action<ProgressNotificationValue> onReport) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value) => onReport(value);
    }

    /// <summary>An in-process MCP server with chosen limits and circuit breaker, against the fake Revit of the test.</summary>
    private sealed class ChainFixture : IAsyncDisposable
    {
        private readonly RevitGateway _gateway;
        private readonly McpServer _server;
        private readonly Task _serverRun;
        private readonly CancellationTokenSource _stop;
        private readonly StreamServerTransport _serverTransport;

        private ChainFixture(McpClient client, McpServer server, Task serverRun, CancellationTokenSource stop, StreamServerTransport serverTransport, RevitGateway gateway)
        {
            Client = client;
            _server = server;
            _serverRun = serverRun;
            _stop = stop;
            _serverTransport = serverTransport;
            _gateway = gateway;
        }

        public McpClient Client { get; }

        public static async Task<ChainFixture> CreateAsync(string sessionsDirectory, BimproxyLimits? limits = null, CircuitBreaker? breaker = null)
        {
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            BimproxyLimits chosen = limits ?? BimproxyLimits.Default;
            var catalog = new McpToolCatalog();
            EgressFilter egress = EgressFilter.ForServer();
            var gateway = new RevitGateway(new SessionStore(sessionsDirectory), chosen, egress, NullLogger<RevitGateway>.Instance);
            var serverTools = new ServerToolExecutor(catalog, egress, gateway);
            var bridge = new ToolCallBridge(catalog, gateway, serverTools, chosen, egress, circuitBreaker: breaker);
            McpServerOptions options = BimproxyMcpServer.CreateOptions(catalog, new SessionToolsetRegistry(), bridge);

            var serverTransport = new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream());
            McpServer server = McpServer.Create(serverTransport, options, NullLoggerFactory.Instance);
            var stop = new CancellationTokenSource();
            Task serverRun = server.RunAsync(stop.Token);
            var clientTransport = new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance);
            McpClient client = await McpClient.CreateAsync(clientTransport, cancellationToken: TestContext.Current.CancellationToken);
            return new ChainFixture(client, server, serverRun, stop, serverTransport, gateway);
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
