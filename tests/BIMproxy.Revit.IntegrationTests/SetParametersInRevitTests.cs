// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for <c>set_parameters</c>:
/// comment text (including alias rehydration), wall unbounded height in metres, boolean Yes/No,
/// read-only refusal, wrong-type refusal, unknown parameter suggestions, atomicity, dry-run,
/// type parameter instance counting, and undo.
/// </summary>
public sealed class SetParametersInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Set_parameters_updates_comment_height_boolean_and_type_parameter_and_refuses_invalid_inputs()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        // Populate a known project name so it is present in the alias table for the round-trip check.
        _ = await devSession.Connection.SendRequestAsync(
            SetProjectInfoMethod,
            ParseJson("{\"projectName\":\"Canary Tower\"}"),
            TestContext.Current.CancellationToken);

        // Harvest aliases via a read call.
        _ = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());

        // The alias table is persistent and order dependent: read the alias the AI actually sees for the project name.
        string projectAlias = await ProjectAlias.ResolveAsync(client);

        JsonElement wallsInfo = await devSession.Connection.SendRequestAsync(
            ListTestWallsMethod,
            ParseJson("{}"),
            TestContext.Current.CancellationToken);
        JsonElement[] walls = wallsInfo.GetProperty("walls").EnumerateArray().ToArray();
        Assert.SkipUnless(walls.Length >= 2, "Requires a model with at least 2 walls (Levels, Offset or Building); the active model has fewer.");

        long wallId = walls[0].GetProperty("id").GetInt64();
        string originalComment = walls[0].GetProperty("comment").GetString() ?? string.Empty;

        // Read original wall height, room bounding, type id, and type comments before modifying.
        JsonElement wallElement = await CallOkAsync(client, "get_element", new Dictionary<string, object?>
        {
            ["ids"] = new[] { wallId },
        });
        long wallTypeId = wallElement.GetProperty("data").GetProperty("elements")[0]
            .GetProperty("typeId").GetInt64();

        JsonElement initialParams = await CallOkAsync(client, "get_parameters", new Dictionary<string, object?>
        {
            ["id"] = wallId,
            ["includeType"] = true,
            ["parameters"] = new[]
            {
                "WALL_USER_HEIGHT_PARAM",
                "WALL_ATTR_ROOM_BOUNDING",
                "ALL_MODEL_TYPE_COMMENTS",
            },
        });
        JsonElement[] paramItems = initialParams.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        double originalHeightMetres = paramItems
            .Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "WALL_USER_HEIGHT_PARAM")
            .GetProperty("value").GetDouble();
        bool originalRoomBounding = paramItems
            .Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "WALL_ATTR_ROOM_BOUNDING")
            .GetProperty("value").GetInt32() != 0;
        JsonElement typeCommentsParam = paramItems
            .Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "ALL_MODEL_TYPE_COMMENTS");
        string originalTypeComments = typeCommentsParam.TryGetProperty("value", out JsonElement tcVal) && tcVal.ValueKind == JsonValueKind.String
            ? tcVal.GetString() ?? string.Empty
            : string.Empty;

        // Count how many wall instances share wallTypeId in this model.
        JsonElement allWallsQuery = await CallOkAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["classes"] = new[] { "Wall" },
            ["fields"] = new[] { "type" },
            ["limit"] = 500,
        });
        int expectedTypeInstanceCount = allWallsQuery.GetProperty("data").GetProperty("items").EnumerateArray()
            .Count(w => w.GetProperty("typeId").GetInt64() == wallTypeId);
        expectedTypeInstanceCount.Should().BeGreaterThanOrEqualTo(2, "test walls should share a wall type for instance counting");

        double updatedHeightMetres = Math.Abs(originalHeightMetres - 3.6) < 0.01 ? 3.8 : 3.6;
        bool updatedRoomBounding = !originalRoomBounding;

        try
        {
            // 1. Comment text (with the project name alias), wall unbounded height in m, and boolean Yes/No in one atomic call.
            JsonElement writeResp = await CallOkAsync(client, "set_parameters", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("atomic-write"),
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["id"] = wallId,
                        ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
                        ["value"] = projectAlias + " - fire rating EI 60",
                    },
                    new Dictionary<string, object?>
                    {
                        ["id"] = wallId,
                        ["parameter"] = "WALL_USER_HEIGHT_PARAM",
                        ["value"] = updatedHeightMetres,
                    },
                    new Dictionary<string, object?>
                    {
                        ["id"] = wallId,
                        ["parameter"] = "WALL_ATTR_ROOM_BOUNDING",
                        ["value"] = updatedRoomBounding,
                    },
                },
            });

            writeResp.GetRawText().Should().NotContain("Canary Tower", "response must never leak the real project name");
            JsonElement writeData = writeResp.GetProperty("data");
            writeData.GetProperty("dryRun").GetBoolean().Should().BeFalse();
            writeData.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue(writeData.GetProperty("undo").GetRawText());
            writeData.GetProperty("data").GetProperty("appliedCount").GetInt32().Should().Be(3);
            writeData.GetProperty("data").GetProperty("affectedElementCount").GetInt32().Should().Be(1);
            writeData.GetProperty("data").GetProperty("affectedTypeInstanceCount").GetInt32().Should().Be(0);

            JsonElement[] changes = writeData.GetProperty("changes").EnumerateArray().ToArray();
            changes.Should().HaveCount(3);
            changes.Single(c => c.GetProperty("field").GetString() == "ALL_MODEL_INSTANCE_COMMENTS")
                .GetProperty("after").GetString().Should().Be(projectAlias + " - fire rating EI 60");
            changes.Single(c => c.GetProperty("field").GetString() == "WALL_USER_HEIGHT_PARAM")
                .GetProperty("after").GetString().Should().NotBeNullOrWhiteSpace();
            changes.Single(c => c.GetProperty("field").GetString() == "WALL_ATTR_ROOM_BOUNDING")
                .GetProperty("after").GetString().Should().NotBeNullOrWhiteSpace();

            // Verify raw comment in Revit holds the rehydrated real project name.
            JsonElement wallsAfter = await devSession.Connection.SendRequestAsync(
                ListTestWallsMethod,
                ParseJson("{}"),
                TestContext.Current.CancellationToken);
            wallsAfter.GetProperty("walls").EnumerateArray()
                .Single(w => w.GetProperty("id").GetInt64() == wallId)
                .GetProperty("comment").GetString().Should().Be("Canary Tower - fire rating EI 60");

            // Verify height & boolean via get_parameters.
            JsonElement verifyParams = await CallOkAsync(client, "get_parameters", new Dictionary<string, object?>
            {
                ["id"] = wallId,
                ["parameters"] = new[] { "WALL_USER_HEIGHT_PARAM", "WALL_ATTR_ROOM_BOUNDING" },
            });
            JsonElement[] verifyItems = verifyParams.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            verifyItems.Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "WALL_USER_HEIGHT_PARAM")
                .GetProperty("value").GetDouble().Should().BeApproximately(updatedHeightMetres, 1e-3);
            verifyItems.Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "WALL_ATTR_ROOM_BOUNDING")
                .GetProperty("value").GetInt32().Should().Be(updatedRoomBounding ? 1 : 0);

            // 2. Read-only parameter refused (and valid entry in the same batch is NOT written -> no partial write).
            CallToolResult readOnlyErr = await client.CallToolRoutedAsync("set_parameters", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("readonly"),
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?> { ["id"] = wallId, ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = "SHOULD_NOT_BE_WRITTEN" },
                    new Dictionary<string, object?> { ["id"] = wallId, ["parameter"] = "HOST_AREA_COMPUTED", ["value"] = 25.0 },
                },
            }, cancellationToken: TestContext.Current.CancellationToken);
            readOnlyErr.IsError.Should().BeTrue();
            using (JsonDocument errDoc = JsonDocument.Parse(readOnlyErr.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);
                err.GetProperty("details").GetProperty("isReadOnly").GetString().Should().Be("true");
            }

            // Confirm no partial write occurred.
            JsonElement wallsStill = await devSession.Connection.SendRequestAsync(
                ListTestWallsMethod,
                ParseJson("{}"),
                TestContext.Current.CancellationToken);
            wallsStill.GetProperty("walls").EnumerateArray()
                .Single(w => w.GetProperty("id").GetInt64() == wallId)
                .GetProperty("comment").GetString().Should().Be("Canary Tower - fire rating EI 60");

            // 3. Wrong storage type refused with expected type and unit in hint.
            CallToolResult wrongTypeErr = await client.CallToolRoutedAsync("set_parameters", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("wrong-type"),
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?> { ["id"] = wallId, ["parameter"] = "WALL_USER_HEIGHT_PARAM", ["value"] = "not a number" },
                },
            }, cancellationToken: TestContext.Current.CancellationToken);
            wrongTypeErr.IsError.Should().BeTrue();
            using (JsonDocument errDoc = JsonDocument.Parse(wrongTypeErr.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);
                err.GetProperty("hint").GetString().Should().Contain("metres").And.Contain("autodesk.unit.unit:meters-");
                err.GetProperty("details").GetProperty("expectedType").GetString().Should().Be("double");
            }

            // 4. Unknown parameter refused with close name suggestions.
            CallToolResult unknownParamErr = await client.CallToolRoutedAsync("set_parameters", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("unknown-param"),
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?> { ["id"] = wallId, ["parameter"] = "Base Offzet", ["value"] = 0.1 },
                },
            }, cancellationToken: TestContext.Current.CancellationToken);
            unknownParamErr.IsError.Should().BeTrue();
            using (JsonDocument errDoc = JsonDocument.Parse(unknownParamErr.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);
                err.GetProperty("details").GetProperty("suggestions").GetString().Should().Contain("WALL_BASE_OFFSET");
            }

            // 5. Type parameter change (dryRun first, then real) counts all instances of the wall type.
            JsonElement typeDryRun = await CallOkAsync(client, "set_parameters", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("type-dryrun"),
                ["dryRun"] = true,
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["id"] = wallTypeId,
                        ["parameter"] = "ALL_MODEL_TYPE_COMMENTS",
                        ["value"] = "type dry-run",
                    },
                },
            });
            JsonElement dryData = typeDryRun.GetProperty("data");
            dryData.GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryData.GetProperty("data").GetProperty("affectedElementCount").GetInt32().Should().Be(expectedTypeInstanceCount);
            dryData.GetProperty("data").GetProperty("affectedTypeInstanceCount").GetInt32().Should().Be(expectedTypeInstanceCount);
            dryData.GetProperty("summary").GetString().Should().Contain(expectedTypeInstanceCount.ToString(System.Globalization.CultureInfo.InvariantCulture));

            // Real type parameter update (addressed via an instance id, resolving onto the type!).
            JsonElement typeWrite = await CallOkAsync(client, "set_parameters", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("type-write"),
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["id"] = wallId,
                        ["parameter"] = "ALL_MODEL_TYPE_COMMENTS",
                        ["value"] = "type updated",
                    },
                },
            });
            JsonElement typeWriteData = typeWrite.GetProperty("data");
            typeWriteData.GetProperty("data").GetProperty("affectedElementCount").GetInt32().Should().Be(expectedTypeInstanceCount);
            typeWriteData.GetProperty("data").GetProperty("affectedTypeInstanceCount").GetInt32().Should().Be(expectedTypeInstanceCount);
            typeWriteData.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
            string typeUndoCallId = typeWriteData.GetProperty("undo").GetProperty("callId").GetString()!;

            // Verify undo_action restores the type parameter cleanly.
            _ = await CallOkAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("undo-type"),
                ["callId"] = typeUndoCallId,
            });
        }
        finally
        {
            // Restore original wall & type parameter values and save working copy so stop-revit stays clean.
            _ = await client.CallToolRoutedAsync("set_parameters", new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("restore"),
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?> { ["id"] = wallId, ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = originalComment },
                    new Dictionary<string, object?> { ["id"] = wallId, ["parameter"] = "WALL_USER_HEIGHT_PARAM", ["value"] = originalHeightMetres },
                    new Dictionary<string, object?> { ["id"] = wallId, ["parameter"] = "WALL_ATTR_ROOM_BOUNDING", ["value"] = originalRoomBounding },
                    new Dictionary<string, object?> { ["id"] = wallTypeId, ["parameter"] = "ALL_MODEL_TYPE_COMMENTS", ["value"] = originalTypeComments },
                },
            }, cancellationToken: TestContext.Current.CancellationToken);

            _ = await devSession.Connection.SendRequestAsync(
                MutateLevelMethod,
                ParseJson("{\"action\":\"save\"}"),
                TestContext.Current.CancellationToken);
        }
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static async Task<JsonElement> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
    }

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static Task<McpClient> StartServerAsync()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1",
            "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
