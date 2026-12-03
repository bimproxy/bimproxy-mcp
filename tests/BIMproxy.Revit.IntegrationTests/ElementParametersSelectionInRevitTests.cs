// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end integration tests for <c>get_element</c>, <c>get_parameters</c>, <c>get_selection</c>,
/// and <c>set_selection</c> against Revit 2027.
/// </summary>
public sealed class ElementParametersSelectionInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string TestSharedParameterGuid = "b1a2c3d4-1010-4a5b-8c9d-0e1f2a3b4c5d";

    [Fact]
    public async Task Get_element_reads_wall_level_and_type_in_request_order_with_not_found()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (walls W-01..W-03).");
        (long wallId, string wallUniqueId, _) = walls.Single(w => w.Mark == "W-01");

        JsonElement levelsResponse = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement l00 = levelsResponse.GetProperty("data").GetProperty("items")[0];
        long levelId = l00.GetProperty("element").GetProperty("id").GetInt64();
        string levelUniqueId = l00.GetProperty("element").GetProperty("uniqueId").GetString()!;

        const long missingId = 999_999_999;
        JsonElement response = await CallAsync(client, "get_element", new Dictionary<string, object?>
        {
            ["ids"] = new[] { levelId, missingId, wallId },
        });

        response.GetProperty("privacy").GetString().Should().Be("protected");
        response.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
        response.GetRawText().Should().NotContain("BIMproxy-Test-");
        response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString())
            .Should().Contain(["document.title", "data.elements[].category.name", "data.elements[].name", "data.types.*.name"]);

        JsonElement data = response.GetProperty("data");
        data.GetProperty("notFound").EnumerateArray().Select(e => e.GetString()).Should().Equal("999999999");

        JsonElement[] elements = data.GetProperty("elements").EnumerateArray().ToArray();
        elements.Should().HaveCount(2);

        // Request order preserved: level first, then wall.
        JsonElement levelInfo = elements[0];
        levelInfo.GetProperty("element").GetProperty("id").GetInt64().Should().Be(levelId);
        levelInfo.GetProperty("element").GetProperty("uniqueId").GetString().Should().Be(levelUniqueId);
        levelInfo.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Levels");
        levelInfo.GetProperty("name").GetString().Should().Be(TestModelNames.Level00);
        levelInfo.GetProperty("isElementType").GetBoolean().Should().BeFalse();
        levelInfo.TryGetProperty("levelId", out _).Should().BeFalse();

        JsonElement wallInfo = elements[1];
        wallInfo.GetProperty("element").GetProperty("id").GetInt64().Should().Be(wallId);
        wallInfo.GetProperty("element").GetProperty("uniqueId").GetString().Should().Be(wallUniqueId);
        wallInfo.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Walls");
        wallInfo.GetProperty("isElementType").GetBoolean().Should().BeFalse();
        wallInfo.GetProperty("levelId").GetInt64().Should().Be(levelId);
        long wallTypeId = wallInfo.GetProperty("typeId").GetInt64();
        wallTypeId.Should().BeGreaterThan(0);
        data.GetProperty("types").GetProperty(wallTypeId.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
        data.GetProperty("levels").GetProperty(levelId.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();

        // Reading by uniqueIds and reading an ElementType itself.
        JsonElement byUnique = await CallAsync(client, "get_element", new Dictionary<string, object?>
        {
            ["uniqueIds"] = new[] { wallUniqueId, "missing-unique-id" },
        });
        byUnique.GetProperty("data").GetProperty("elements").GetArrayLength().Should().Be(1);
        byUnique.GetProperty("data").GetProperty("elements")[0].GetProperty("element").GetProperty("id").GetInt64().Should().Be(wallId);
        byUnique.GetProperty("data").GetProperty("notFound").EnumerateArray().Select(e => e.GetString()).Should().Equal("missing-unique-id");

        JsonElement typeResponse = await CallAsync(client, "get_element", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallTypeId },
        });
        JsonElement typeInfo = typeResponse.GetProperty("data").GetProperty("elements")[0];
        typeInfo.GetProperty("isElementType").GetBoolean().Should().BeTrue();
        typeInfo.TryGetProperty("typeId", out _).Should().BeFalse();

        // Invalid argument combinations are rejected cleanly.
        CallToolResult both = await client.CallToolRoutedAsync("get_element", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId },
            ["uniqueIds"] = new[] { wallUniqueId },
        }, cancellationToken: TestContext.Current.CancellationToken);
        both.IsError.Should().BeTrue();
        both.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    [Theory]
    [InlineData("WALL_BASE_OFFSET")]
    [InlineData("Base Offset")]
    [InlineData("Décalage inférieur")]
    [InlineData("decalage inferieur")]
    public async Task Get_parameters_resolves_wall_base_offset_in_metres_across_languages(string query)
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (walls W-01..W-03).");
        (long wallId, _, _) = walls.Single(w => w.Mark == "W-01");

        JsonElement response = await CallAsync(client, "get_parameters", new Dictionary<string, object?>
        {
            ["id"] = wallId,
            ["parameters"] = new[] { query },
        });

        response.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        response.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
        response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString())
            .Should().Contain(["data.items[].parameter.name", "data.items[].value", "data.items[].displayValue"]);

        JsonElement data = response.GetProperty("data");
        data.GetProperty("totalCount").GetInt32().Should().Be(1);
        JsonElement item = data.GetProperty("items")[0];
        item.GetProperty("parameter").GetProperty("builtIn").GetString().Should().Be("WALL_BASE_OFFSET");
        item.GetProperty("storageType").GetString().Should().Be("double");
        item.GetProperty("value").GetDouble().Should().Be(0.25);
        item.GetProperty("unit").GetString().Should().StartWith("autodesk.unit.unit:meters-");
        item.GetProperty("displayValue").GetString().Should().NotBeNullOrWhiteSpace();
        item.GetProperty("isInstance").GetBoolean().Should().BeTrue();
        item.GetProperty("isShared").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Get_parameters_reads_shared_guid_text_element_ref_and_type_parameters()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Any(w => w.Mark == "W-01"), "Requires BIMproxy-Test-Levels.rvt or BIMproxy-Test-Offset.rvt (walls W-01..W-03).");
        (long wallId, _, _) = walls.Single(w => w.Mark == "W-01");

        JsonElement response = await CallAsync(client, "get_parameters", new Dictionary<string, object?>
        {
            ["id"] = wallId,
            ["parameters"] = new[]
            {
                TestSharedParameterGuid,
                "ALL_MODEL_INSTANCE_COMMENTS",
                "WALL_BASE_CONSTRAINT",
                "HOST_AREA_COMPUTED",
            },
        });

        JsonElement[] items = response.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        items.Should().HaveCount(4);

        // Shared text instance parameter by GUID (FreeText, no displayValue).
        JsonElement shared = items[0];
        shared.GetProperty("parameter").GetProperty("sharedGuid").GetString().Should().Be(TestSharedParameterGuid);
        shared.GetProperty("parameter").GetProperty("name").GetString().Should().Be(TestModelNames.SharedTag);
        shared.GetProperty("storageType").GetString().Should().Be("string");
        shared.GetProperty("value").GetString().Should().Be("SP-WALL-01");
        shared.GetProperty("isShared").GetBoolean().Should().BeTrue();
        shared.GetProperty("isInstance").GetBoolean().Should().BeTrue();
        shared.TryGetProperty("displayValue", out _).Should().BeFalse();

        // Built-in text instance parameter (FreeText, no displayValue).
        JsonElement comment = items[1];
        comment.GetProperty("parameter").GetProperty("builtIn").GetString().Should().Be("ALL_MODEL_INSTANCE_COMMENTS");
        comment.GetProperty("storageType").GetString().Should().Be("string");
        comment.GetProperty("value").GetString().Should().Be(TestModelNames.Wall1Comment);
        comment.GetProperty("isShared").GetBoolean().Should().BeFalse();
        comment.GetProperty("isInstance").GetBoolean().Should().BeTrue();
        comment.TryGetProperty("displayValue", out _).Should().BeFalse();

        // ElementId parameter -> ElementRef.
        JsonElement baseConstraint = items[2];
        baseConstraint.GetProperty("storageType").GetString().Should().Be("elementId");
        baseConstraint.GetProperty("value").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
        baseConstraint.GetProperty("value").GetProperty("uniqueId").GetString().Should().NotBeNullOrWhiteSpace();
        baseConstraint.GetProperty("displayValue").GetString().Should().Be(TestModelNames.Level00);

        // Area double parameter -> square metres.
        JsonElement area = items[3];
        area.GetProperty("storageType").GetString().Should().Be("double");
        area.GetProperty("value").GetDouble().Should().BeGreaterThan(0);
        area.GetProperty("unit").GetString().Should().StartWith("autodesk.unit.unit:squareMeters-");

        // includeType returns both instance and type parameters.
        JsonElement withType = await CallAsync(client, "get_parameters", new Dictionary<string, object?>
        {
            ["id"] = wallId,
            ["includeType"] = true,
            ["limit"] = 500,
        });
        JsonElement[] allParams = withType.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        allParams.Should().Contain(p => p.GetProperty("isInstance").GetBoolean());
        allParams.Should().Contain(p => !p.GetProperty("isInstance").GetBoolean());

        // Unknown parameter name returns invalid_arguments with suggestions.
        CallToolResult unknown = await client.CallToolRoutedAsync("get_parameters", new Dictionary<string, object?>
        {
            ["id"] = wallId,
            ["parameters"] = new[] { "Base Offzet" },
        }, cancellationToken: TestContext.Current.CancellationToken);
        unknown.IsError.Should().BeTrue();
        using JsonDocument errDoc = JsonDocument.Parse(unknown.Content.OfType<TextContentBlock>().Single().Text);
        JsonElement err = errDoc.RootElement.GetProperty("error");
        err.GetProperty("code").GetString().Should().Be("invalid_arguments");
        err.GetProperty("details").GetProperty("suggestions").GetString().Should().Contain("WALL_BASE_OFFSET");
    }

    [Fact]
    public async Task Set_selection_and_get_selection_round_trip_and_invalid_id_leaves_selection_unchanged()
    {
        await using McpClient client = await StartServerAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync();
        Assert.SkipUnless(walls.Length >= 2, "Requires a model with at least 2 walls (Levels, Offset or Building); the active model has fewer.");
        long[] targetIds = walls.Take(2).Select(w => w.Id).OrderBy(id => id).ToArray();

        try
        {
            JsonElement before = await CallAsync(client, "get_selection", new Dictionary<string, object?>());
            string versionBefore = before.GetProperty("modelVersion").GetString()!;

            // Select 2 walls: must not open a transaction (modelVersion stays identical).
            JsonElement setResult = await CallAsync(client, "set_selection", new Dictionary<string, object?>
            {
                ["ids"] = targetIds,
            });
            setResult.GetProperty("data").GetProperty("count").GetInt32().Should().Be(2);
            setResult.GetProperty("modelVersion").GetString().Should().Be(versionBefore);

            // Round trip via get_selection with pagination.
            JsonElement firstPage = await CallAsync(client, "get_selection", new Dictionary<string, object?> { ["limit"] = 1 });
            JsonElement firstData = firstPage.GetProperty("data");
            firstData.GetProperty("count").GetInt32().Should().Be(2);
            firstData.GetProperty("items").GetArrayLength().Should().Be(1);
            firstData.GetProperty("items")[0].GetProperty("id").GetInt64().Should().Be(targetIds[0]);
            string cursor = firstData.GetProperty("nextCursor").GetString()!;

            JsonElement secondPage = await CallAsync(client, "get_selection", new Dictionary<string, object?> { ["limit"] = 1, ["cursor"] = cursor });
            JsonElement secondData = secondPage.GetProperty("data");
            secondData.GetProperty("count").GetInt32().Should().Be(2);
            secondData.GetProperty("items").GetArrayLength().Should().Be(1);
            secondData.GetProperty("items")[0].GetProperty("id").GetInt64().Should().Be(targetIds[1]);
            secondData.TryGetProperty("nextCursor", out _).Should().BeFalse();

            // Invalid id -> invalid_arguments listing the bad id, selection remains unchanged.
            CallToolResult invalid = await client.CallToolRoutedAsync("set_selection", new Dictionary<string, object?>
            {
                ["ids"] = new[] { targetIds[0], 999_999_999L },
            }, cancellationToken: TestContext.Current.CancellationToken);
            invalid.IsError.Should().BeTrue();
            using (JsonDocument errDoc = JsonDocument.Parse(invalid.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("details").GetProperty("invalidIds").GetString().Should().Contain("999999999");
            }

            JsonElement unchanged = await CallAsync(client, "get_selection", new Dictionary<string, object?>());
            unchanged.GetProperty("data").GetProperty("count").GetInt32().Should().Be(2);
            unchanged.GetProperty("data").GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetInt64())
                .Should().Equal(targetIds);
        }
        finally
        {
            JsonElement cleared = await CallAsync(client, "set_selection", new Dictionary<string, object?>
            {
                ["ids"] = Array.Empty<long>(),
            });
            cleared.GetProperty("data").GetProperty("count").GetInt32().Should().Be(0);
        }
    }

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        using ClientSession devSession = await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        using JsonDocument emptyParams = JsonDocument.Parse("{}");
        JsonElement result = await devSession.Connection.SendRequestAsync(ListTestWallsMethod, emptyParams.RootElement, TestContext.Current.CancellationToken);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (
                w.GetProperty("id").GetInt64(),
                w.GetProperty("uniqueId").GetString()!,
                w.GetProperty("mark").GetString()!))
            .ToArray();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static Task<McpClient> StartServerAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
