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
/// Revit 2027 integration tests of the withheld coordinates on <c>BIMproxy-Test-Offset.rvt</c> (shared position 100 m, 200 m, 5 m, true north at 30 degrees):
/// below the Open privacy level no tool returns a real-world coordinate and the shared frame is refused; at the Open level the same
/// calls return the values of the model. The privacy level is read from each response, so the same tests run at the three levels:
/// the level is chosen in <c>%LOCALAPPDATA%\BIMproxy\settings.json</c> before Revit starts (<c>privacyLevel</c>, plus
/// <c>openConfirmed</c> for Open).
/// </summary>
public sealed class WithheldCoordinatesInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string WarningCode = "real_world_coordinates_withheld";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Get_coordinates_withholds_the_real_world_position_below_the_open_level()
    {
        await using McpClient client = await StartOffsetModelAsync();

        JsonElement response = await CallAsync(client, "run_tool", Gateway("get_coordinates", new()));
        bool open = IsOpen(response);
        JsonElement data = response.GetProperty("data");
        JsonElement baseCoordinates = data.GetProperty("projectBasePoint");
        JsonElement survey = data.GetProperty("surveyPoint");

        // Kept at every level: the internal position of the project base point, orientation and state, the angle to true north.
        baseCoordinates.GetProperty("position").GetArrayLength().Should().Be(3);
        baseCoordinates.GetProperty("position")[2].GetDouble().Should().BeApproximately(10, 1e-3);
        baseCoordinates.GetProperty("element").GetProperty("id").GetInt64().Should().BePositive();
        survey.GetProperty("clipped").ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
        survey.GetProperty("element").GetProperty("id").GetInt64().Should().BePositive();
        data.GetProperty("angleToTrueNorth").GetDouble().Should().BeApproximately(30, 1e-6);
        data.GetProperty("activeLocation").GetProperty("angleToTrueNorth").GetDouble().Should().BeApproximately(30, 1e-6);

        JsonElement[] locations = data.GetProperty("locations").EnumerateArray().Append(data.GetProperty("activeLocation")).ToArray();
        if (open)
        {
            // The values of the model: this is what proves the checks below can see a leak.
            survey.GetProperty("position")[0].GetDouble().Should().BeApproximately(-186.6025, 1e-3);
            survey.GetProperty("position")[1].GetDouble().Should().BeApproximately(-123.2051, 1e-3);
            survey.GetProperty("position")[2].GetDouble().Should().BeApproximately(-5, 1e-3);
            survey.GetProperty("eastWest").GetDouble().Should().BeApproximately(0, 1e-3);
            baseCoordinates.GetProperty("eastWest").ValueKind.Should().Be(JsonValueKind.Number);
            baseCoordinates.GetProperty("northSouth").ValueKind.Should().Be(JsonValueKind.Number);
            baseCoordinates.GetProperty("elevation").ValueKind.Should().Be(JsonValueKind.Number);
            foreach (JsonElement location in locations.Where(l => l.GetProperty("isActive").GetBoolean()))
            {
                location.GetProperty("eastWest").GetDouble().Should().BeApproximately(100, 1e-3);
                location.GetProperty("northSouth").GetDouble().Should().BeApproximately(200, 1e-3);
                location.GetProperty("elevation").GetDouble().Should().BeApproximately(5, 1e-3);
            }

            WarningCodes(response).Should().NotContain(WarningCode);
        }
        else
        {
            foreach (string name in new[] { "eastWest", "northSouth", "elevation" })
            {
                baseCoordinates.TryGetProperty(name, out _).Should().BeFalse("the shared " + name + " of the project base point is withheld");
                survey.TryGetProperty(name, out _).Should().BeFalse("the shared " + name + " of the survey point is withheld");
                foreach (JsonElement location in locations)
                {
                    location.TryGetProperty(name, out _).Should().BeFalse("the " + name + " of the project locations is withheld");
                }
            }

            survey.TryGetProperty("position", out _).Should().BeFalse("the internal position of the survey point is the offset of the site");
            WarningCodes(response).Count(c => c == WarningCode).Should().Be(1, "one warning per response");
        }
    }

    [Fact]
    public async Task Document_info_and_model_overview_withhold_only_the_survey_point()
    {
        await using McpClient client = await StartOffsetModelAsync();

        foreach (string tool in new[] { "get_document_info", "get_model_overview" })
        {
            JsonElement response = await CallAsync(client, tool, new());
            JsonElement coordinates = response.GetProperty("data").GetProperty("coordinates");

            coordinates.GetProperty("projectBasePoint").GetProperty("z").GetDouble().Should().BeApproximately(10, 1e-3);
            coordinates.GetProperty("angleToTrueNorth").GetDouble().Should().BeApproximately(30, 1e-6);
            coordinates.GetProperty("sharedCoordinatesAcquired").GetBoolean().Should().BeTrue();
            if (IsOpen(response))
            {
                coordinates.GetProperty("surveyPoint").GetProperty("x").GetDouble().Should().BeApproximately(-186.6025, 1e-3);
                coordinates.GetProperty("surveyPoint").GetProperty("y").GetDouble().Should().BeApproximately(-123.2051, 1e-3);
                coordinates.GetProperty("surveyPoint").GetProperty("z").GetDouble().Should().BeApproximately(-5, 1e-3);
                WarningCodes(response).Should().NotContain(WarningCode, tool);
            }
            else
            {
                coordinates.TryGetProperty("surveyPoint", out _).Should().BeFalse(tool + " withholds the survey point");
                WarningCodes(response).Count(c => c == WarningCode).Should().Be(1, tool);
            }
        }
    }

    [Fact]
    public async Task Set_coordinates_result_withholds_what_get_coordinates_withholds()
    {
        await using McpClient client = await StartOffsetModelAsync();

        // A dry run that moves the project base point onto its own internal position (kept at every level) changes nothing and returns the points.
        JsonElement response = await CallAsync(client, "run_write_tool", Gateway("set_coordinates", new()
        {
            ["operation"] = "move_base_point",
            ["position"] = new[] { 0.0, 0.0, 10.0 },
            ["dryRun"] = true,
            ["idempotencyKey"] = "test-withheld-" + Guid.NewGuid().ToString("N"),
        }));
        JsonElement result = response.GetProperty("data").GetProperty("data");
        JsonElement survey = result.GetProperty("surveyPoint");
        JsonElement baseCoordinates = result.GetProperty("projectBasePoint");

        baseCoordinates.GetProperty("position").GetArrayLength().Should().Be(3);
        result.GetProperty("angleToTrueNorth").GetDouble().Should().BeApproximately(30, 1e-6);
        if (IsOpen(response))
        {
            survey.GetProperty("eastWest").GetDouble().Should().BeApproximately(0, 1e-3);
            survey.GetProperty("position").GetArrayLength().Should().Be(3);
            WarningCodes(response).Should().NotContain(WarningCode);
        }
        else
        {
            foreach (string name in new[] { "eastWest", "northSouth", "elevation" })
            {
                baseCoordinates.TryGetProperty(name, out _).Should().BeFalse();
                survey.TryGetProperty(name, out _).Should().BeFalse();
            }

            survey.TryGetProperty("position", out _).Should().BeFalse();
            WarningCodes(response).Count(c => c == WarningCode).Should().Be(1);
        }
    }

    [Fact]
    public async Task The_shared_frame_is_refused_below_the_open_level_and_the_other_frames_always_work()
    {
        await using McpClient client = await StartOffsetModelAsync();
        (long wallId, _, _) = (await ListTestWallsAsync()).Single(w => w.Mark == "W-01");

        bool open = false;
        foreach (string frame in new[] { "internal", "project" })
        {
            JsonElement response = await CallAsync(client, "get_element_geometry", new() { ["ids"] = new[] { wallId }, ["frame"] = frame });
            open = IsOpen(response);
            response.GetProperty("data").GetProperty("frame").GetString().Should().Be(frame);
            WarningCodes(response).Should().NotContain(WarningCode, "a frame that is not shared reveals nothing");
        }

        CallToolResult shared = await client.CallToolRoutedAsync("get_element_geometry", new Dictionary<string, object?> { ["ids"] = new[] { wallId }, ["frame"] = "shared" }, cancellationToken: Ct);
        if (open)
        {
            shared.IsError.Should().NotBe(true);
            using JsonDocument document = JsonDocument.Parse(Text(shared));
            document.RootElement.GetProperty("data").GetProperty("frame").GetString().Should().Be("shared");
        }
        else
        {
            shared.IsError.Should().BeTrue();
            Text(shared).Should().Contain("withheld_by_privacy").And.Contain("internal");
        }
    }

    private static bool IsOpen(JsonElement response) => response.GetProperty("privacy").GetString() == "open";

    private static string?[] WarningCodes(JsonElement response) =>
        response.TryGetProperty("warnings", out JsonElement warnings)
            ? warnings.EnumerateArray().Select(w => w.GetProperty("code").GetString()).ToArray()
            : [];

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        using ClientSession dev = await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, Ct);
        using JsonDocument emptyParams = JsonDocument.Parse("{}");
        JsonElement result = await dev.Connection.SendRequestAsync(ListTestWallsMethod, emptyParams.RootElement, Ct);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (w.GetProperty("id").GetInt64(), w.GetProperty("uniqueId").GetString()!, w.GetProperty("mark").GetString()!))
            .ToArray();
    }

    private static async Task<McpClient> StartOffsetModelAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        McpClient client = await McpClient.CreateAsync(transport, cancellationToken: Ct);
        try
        {
            JsonElement levels = await CallAsync(client, "list_levels", new());
            double first = levels.GetProperty("data").GetProperty("items")[0].GetProperty("elevation").GetDouble();
            Assert.SkipUnless(Math.Abs(first - (-10.0)) < 0.01, "Requires BIMproxy-Test-Offset.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Offset.rvt).");
            return client;
        }
        catch
        {
            // A skip (wrong model) or a failed call must not leave the server process running with its pipe connection open:
            // a few such leftovers would hold every connection slot of the add-in for the rest of the test run.
            await client.DisposeAsync();
            throw;
        }
    }
}
