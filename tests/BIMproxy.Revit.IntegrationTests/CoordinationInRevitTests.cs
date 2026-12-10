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
/// Revit 2027 integration tests for toolset <c>coordination</c> on <c>BIMproxy-Test-Building.rvt</c> with a temporary allowed
/// folder holding a copy of <c>BIMproxy-Test-Link.rvt</c>: link it at the origin, list it, reload it, read the coordinates, move the
/// survey point and undo, try to acquire the coordinates of the link, unload it with confirmation and remove it. The model ends as it
/// started (the link removed). The test models are not workshared, so <c>assign_worksets</c> is checked for its refusal.
/// </summary>
public sealed class CoordinationInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";

    [Fact]
    public async Task Link_reload_coordinates_unload_and_remove_leave_the_model_as_it_started()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        string? source = FindLinkModel();
        Assert.SkipUnless(source is not null, "Requires tests/models/BIMproxy-Test-Link.rvt.");

        string folder = Path.Combine(Path.GetTempPath(), "bimproxy-test-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(folder);
        File.Copy(source!, Path.Combine(folder, "BIMproxy-Link-Copy.rvt"));

        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();
        await SaveAsync(dev);
        int linksBefore = await CountLinksAsync(client);
        long? linkType = null;
        string? linkCallId = null;
        string? moveCallId = null;

        try
        {
            // 1. Nothing allowed, escapes and unknown aliases are refused with the way out.
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[]}"), Ct);
            CallToolResult none = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "link_revit", ["folder"] = "liens", ["path"] = "BIMproxy-Link-Copy.rvt", ["idempotencyKey"] = Key("none") }), cancellationToken: Ct);
            none.IsError.Should().BeTrue();
            Text(none).Should().Contain("folder_not_allowed");

            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":[{\"alias\":\"liens\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":false}]}"), Ct);
            CallToolResult escape = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "link_revit", ["folder"] = "liens", ["path"] = "../escape.rvt", ["idempotencyKey"] = Key("escape") }), cancellationToken: Ct);
            escape.IsError.Should().BeTrue();
            Text(escape).Should().Contain("folder_not_allowed");
            CallToolResult wrongKind = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "link_revit", ["folder"] = "liens", ["path"] = "plan.dwg", ["idempotencyKey"] = Key("kind") }), cancellationToken: Ct);
            wrongKind.IsError.Should().BeTrue();
            Text(wrongKind).Should().Contain("invalid_arguments");

            // 2. A dry run changes nothing; the real link is placed origin to origin and listed as loaded.
            JsonElement dry = await WriteAsync(client, "manage_links", new() { ["operation"] = "link_revit", ["folder"] = "liens", ["path"] = "BIMproxy-Link-Copy.rvt", ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await CountLinksAsync(client)).Should().Be(linksBefore);

            JsonElement linked = await WriteAsync(client, "manage_links", new() { ["operation"] = "link_revit", ["folder"] = "liens", ["path"] = "BIMproxy-Link-Copy.rvt", ["placement"] = "origin" });
            linkCallId = UndoId(linked);
            JsonElement data = linked.GetProperty("data").GetProperty("data");
            linkType = data.GetProperty("linkType").GetProperty("id").GetInt64();
            long instance = data.GetProperty("instance").GetProperty("id").GetInt64();
            linked.GetRawText().Should().NotContain(folder.Replace("\\", "\\\\", StringComparison.Ordinal), "full paths never leave BIMproxy");
            (await CountLinksAsync(client)).Should().Be(linksBefore + 1);
            (await LinkAsync(client, instance)).GetProperty("loadState").GetString().Should().Be("loaded");

            // 3. Coordinates: read, move the survey point and undo it.
            JsonElement coordinatesResponse = await ReadAsync(client, "get_coordinates", new());
            bool open = coordinatesResponse.GetProperty("privacy").GetString() == "open";
            JsonElement coordinates = coordinatesResponse.GetProperty("data");
            coordinates.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("instance").GetProperty("id").GetInt64()).Should().Contain(instance);
            JsonElement survey = coordinates.GetProperty("surveyPoint");
            survey.TryGetProperty("position", out JsonElement surveyPosition).Should().Be(open, "the survey point position is withheld below the Open level");
            long surveyId = survey.GetProperty("element").GetProperty("id").GetInt64();

            // Below the Open level the position is not readable: the move goes to a fixed point and the undo restores the model.
            double x = open ? surveyPosition[0].GetDouble() : 0;
            double y = open ? surveyPosition[1].GetDouble() : 0;
            if (survey.GetProperty("pinned").GetBoolean())
            {
                JsonElement unpinned = await WriteAsync(client, "modify_elements", new() { ["ids"] = new[] { surveyId }, ["operation"] = "unpin" });
                moveCallId = UndoId(unpinned);
            }

            JsonElement moved = await WriteAsync(client, "set_coordinates", new() { ["operation"] = "move_survey_point", ["position"] = new[] { x + 1.5, y + 2.5 } });
            JsonElement movedPoint = moved.GetProperty("data").GetProperty("data").GetProperty("surveyPoint");
            if (open)
            {
                JsonElement afterMove = movedPoint.GetProperty("position");
                afterMove[0].GetDouble().Should().BeApproximately(x + 1.5, 0.001);
                afterMove[1].GetDouble().Should().BeApproximately(y + 2.5, 0.001);
            }
            else
            {
                movedPoint.TryGetProperty("position", out _).Should().BeFalse();
                movedPoint.TryGetProperty("eastWest", out _).Should().BeFalse();
            }

            await UndoAsync(client, moved);
            if (open)
            {
                JsonElement restored = (await ReadAsync(client, "get_coordinates", new())).GetProperty("data").GetProperty("surveyPoint").GetProperty("position");
                restored[0].GetDouble().Should().BeApproximately(x, 0.001);
                restored[1].GetDouble().Should().BeApproximately(y, 0.001);
            }

            // 4. Reload: a transaction-less operation that clears Revit's undo list, still listed as loaded.
            JsonElement reloaded = await WriteAsync(client, "manage_links", new() { ["operation"] = "reload", ["linkTypeId"] = linkType });
            reloaded.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            (await LinkAsync(client, instance)).GetProperty("loadState").GetString().Should().Be("loaded");

            // 4b. Reload, reload_from and unload are refused up front inside execute_batch (Revit refuses them in a transaction).
            CallToolResult batchedReload = await client.CallToolRoutedAsync(
                "execute_batch",
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "manage_links",
                            ["arguments"] = new Dictionary<string, object?> { ["operation"] = "reload", ["linkTypeId"] = linkType },
                        },
                    },
                    ["idempotencyKey"] = Key("batch-reload"),
                },
                cancellationToken: Ct);
            batchedReload.IsError.Should().BeTrue();
            Text(batchedReload).Should().Contain("execute_batch");
            (await LinkAsync(client, instance)).GetProperty("loadState").GetString().Should().Be("loaded");

            // 5. Acquire the coordinates of the link: a dry run validates; a real run is not undoable by undo_action (Ctrl+Z hint),
            // and Revit refuses it when the coordinate systems are the same.
            JsonElement acquireDry = await WriteAsync(client, "set_coordinates", new() { ["operation"] = "acquire_from_link", ["linkInstanceId"] = instance, ["dryRun"] = true });
            acquireDry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            CallToolResult publishUnconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("set_coordinates", new() { ["operation"] = "publish_to_link", ["linkInstanceId"] = instance, ["idempotencyKey"] = Key("publish") }), cancellationToken: Ct);
            publishUnconfirmed.IsError.Should().BeTrue();
            Text(publishUnconfirmed).Should().Contain("confirmation_required");
            CallToolResult acquire = await client.CallToolRoutedAsync("run_write_tool", Gateway("set_coordinates", new() { ["operation"] = "acquire_from_link", ["linkInstanceId"] = instance, ["idempotencyKey"] = Key("acquire") }), cancellationToken: Ct);
            if (acquire.IsError != true)
            {
                using JsonDocument acquired = JsonDocument.Parse(Text(acquire));
                acquired.RootElement.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            }

            // 6. Unload needs confirmation; once unloaded the link is listed as unloaded, then removed with its type.
            CallToolResult unloadUnconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "unload", ["linkTypeId"] = linkType, ["idempotencyKey"] = Key("unload") }), cancellationToken: Ct);
            unloadUnconfirmed.IsError.Should().BeTrue();
            Text(unloadUnconfirmed).Should().Contain("confirmation_required");
            _ = await WriteAsync(client, "manage_links", new() { ["operation"] = "unload", ["linkTypeId"] = linkType, ["confirm"] = true });
            (await LinkAsync(client, instance)).GetProperty("loadState").GetString().Should().Be("unloaded");

            CallToolResult removeUnconfirmed = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = linkType, ["idempotencyKey"] = Key("remove") }), cancellationToken: Ct);
            removeUnconfirmed.IsError.Should().BeTrue();
            Text(removeUnconfirmed).Should().Contain("confirmation_required");
            JsonElement removed = await WriteAsync(client, "manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = linkType, ["confirm"] = true });
            removed.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            linkType = null;
            linkCallId = null;
            (await CountLinksAsync(client)).Should().Be(linksBefore);

            // 7. Assign worksets: the test models are not workshared.
            CallToolResult notWorkshared = await client.CallToolRoutedAsync("run_write_tool", Gateway("assign_worksets", new() { ["ids"] = new[] { surveyId }, ["worksetId"] = 1, ["idempotencyKey"] = Key("workset") }), cancellationToken: Ct);
            notWorkshared.IsError.Should().BeTrue();
            Text(notWorkshared).Should().Contain("not workshared");
        }
        finally
        {
            if (linkType is not null)
            {
                _ = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("manage_links", new() { ["operation"] = "remove", ["linkTypeId"] = linkType, ["confirm"] = true, ["idempotencyKey"] = Key("cleanup") }),
                    cancellationToken: Ct);
            }

            if (moveCallId is not null)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = moveCallId, ["idempotencyKey"] = Key("cleanup-pin") }, cancellationToken: Ct);
            }

            _ = linkCallId;
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            await SaveAsync(dev);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string? FindLinkModel()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "tests", "models", "BIMproxy-Test-Link.rvt");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<int> CountLinksAsync(McpClient client)
    {
        JsonElement links = await CallAsync(client, "list_links", new() { ["kind"] = "revit", ["limit"] = 500 });
        return links.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> LinkAsync(McpClient client, long instance)
    {
        JsonElement links = await CallAsync(client, "list_links", new() { ["kind"] = "revit", ["limit"] = 500 });
        return links.GetProperty("data").GetProperty("items").EnumerateArray().First(l => l.GetProperty("instance").GetProperty("id").GetInt64() == instance);
    }

    private static Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_tool", Gateway(tool, arguments));

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallAsync(client, "run_write_tool", Gateway(tool, arguments));
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, Ct);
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
        return McpClient.CreateAsync(transport, cancellationToken: Ct);
    }
}
