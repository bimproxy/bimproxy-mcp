// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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
/// Shared helpers of the verification probe tests: MCP calls, and the Debug-only test hook
/// <c>bimproxy/dev/verification</c> that runs the probes in Revit on the ids of a real write.
/// </summary>
internal static class VerificationSupport
{
    public const string VerificationMethod = IpcProtocol.DevMethodPrefix + "verification";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    public static string NewKey(string prefix) => "test-p12-" + prefix + "-" + Guid.NewGuid().ToString("N");

    public static Task<McpClient> StartServerAsync()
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

    public static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, TestContext.Current.CancellationToken);
    }

    public static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>Ids of the elements a write created (the response lists at most 100).</summary>
    public static List<long> Created(JsonElement response) =>
        response.GetProperty("data").GetProperty("created").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToList();

    /// <summary>Levels of the open model by name: id and elevation in metres (project frame).</summary>
    public static async Task<Dictionary<string, (long Id, double Elevation)>> LevelsAsync(McpClient client)
    {
        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        return levels.GetProperty("data").GetProperty("items").EnumerateArray().ToDictionary(
            l => l.GetProperty("name").GetString()!,
            l => (l.GetProperty("element").GetProperty("id").GetInt64(), l.GetProperty("elevation").GetDouble()),
            StringComparer.Ordinal);
    }

    /// <summary>Ids of every wall of the open model, ascending.</summary>
    public static async Task<long[]> WallIdsAsync(ClientSession dev)
    {
        JsonElement result = await dev.Connection.SendRequestAsync(ListTestWallsMethod, Parse("{}"), TestContext.Current.CancellationToken);
        return result.GetProperty("walls").EnumerateArray().Select(w => w.GetProperty("id").GetInt64()).OrderBy(id => id).ToArray();
    }

    /// <summary>The type of the first wall of the model (create_wall needs one).</summary>
    public static async Task<long> WallTypeIdAsync(McpClient client, ClientSession dev)
    {
        long[] walls = await WallIdsAsync(dev);
        JsonElement meta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { walls[0] } });
        return meta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
    }

    public static async Task<List<long>> CreateWallsAsync(McpClient client, long typeId, long levelId, double[][] points, double height = 3.0, double? baseOffset = null, bool closed = false)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["points"] = points,
            ["typeId"] = typeId,
            ["baseLevelId"] = levelId,
            ["height"] = height,
            ["idempotencyKey"] = NewKey("walls"),
        };
        if (baseOffset is { } offset)
        {
            arguments["baseOffset"] = offset;
        }

        if (closed)
        {
            arguments["closed"] = true;
        }

        return Created(await CallSuccessAsync(client, "create_wall", arguments));
    }

    /// <summary>Runs the probes in Revit on the given ids and returns the hook answer (<c>facts</c>, <c>elapsedMs</c>).</summary>
    public static async Task<JsonElement> ProbeAsync(
        ClientSession dev,
        IEnumerable<long> created,
        IEnumerable<long>? modified = null,
        bool lastWriteFailures = false,
        int? sampleSize = null,
        int? timeBudgetMs = null,
        int repeat = 1)
    {
        var json = new StringBuilder("{\"action\":\"probe\"");
        json.Append(",\"createdIds\":[").Append(string.Join(",", created.Select(Invariant))).Append(']');
        json.Append(",\"modifiedIds\":[").Append(string.Join(",", (modified ?? []).Select(Invariant))).Append(']');
        json.Append(",\"useLastWriteFailures\":").Append(lastWriteFailures ? "true" : "false");
        json.Append(",\"repeat\":").Append(Invariant(repeat));
        if (sampleSize is { } size)
        {
            json.Append(",\"sampleSize\":").Append(Invariant(size));
        }

        if (timeBudgetMs is { } budget)
        {
            json.Append(",\"timeBudgetMs\":").Append(Invariant(budget));
        }

        json.Append('}');
        return await dev.Connection.SendRequestAsync(VerificationMethod, Parse(json.ToString()), TestContext.Current.CancellationToken);
    }

    public static async Task<JsonElement> DevAsync(ClientSession dev, string json) =>
        await dev.Connection.SendRequestAsync(VerificationMethod, Parse(json), TestContext.Current.CancellationToken);

    /// <summary>Deletes what a test created (ids that no longer exist are skipped by the caller's list).</summary>
    public static async Task DeleteAsync(McpClient client, IEnumerable<long> ids)
    {
        long[] all = ids.Distinct().ToArray();
        if (all.Length == 0)
        {
            return;
        }

        CallToolResult result = await client.CallToolRoutedAsync(
            "delete_elements",
            new Dictionary<string, object?> { ["ids"] = all, ["confirm"] = true, ["idempotencyKey"] = NewKey("cleanup") },
            cancellationToken: TestContext.Current.CancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine("cleanup: " + (result.IsError == true ? "failed " : "ok ") + string.Join(",", all.Select(Invariant)));
    }

    /// <summary>The fact of the wall whose axis runs between the two points (either direction), with its flags in the given direction.</summary>
    public static (JsonElement Wall, bool JoinedAtFirst, bool JoinedAtSecond) WallBetween(JsonElement walls, double x1, double y1, double x2, double y2)
    {
        foreach (JsonElement w in walls.EnumerateArray())
        {
            double sx = w.GetProperty("startX").GetDouble();
            double sy = w.GetProperty("startY").GetDouble();
            double ex = w.GetProperty("endX").GetDouble();
            double ey = w.GetProperty("endY").GetDouble();
            bool js = w.GetProperty("joinedAtStart").GetBoolean();
            bool je = w.GetProperty("joinedAtEnd").GetBoolean();
            if (Near(sx, x1) && Near(sy, y1) && Near(ex, x2) && Near(ey, y2))
            {
                return (w, js, je);
            }

            if (Near(sx, x2) && Near(sy, y2) && Near(ex, x1) && Near(ey, y1))
            {
                return (w, je, js);
            }
        }

        throw new InvalidOperationException("No wall fact between the two points: " + walls.GetRawText());
    }

    public static bool Near(double a, double b, double tolerance = 1e-6) => Math.Abs(a - b) <= tolerance;

    public static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Invariant(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static JsonElement Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);
}
