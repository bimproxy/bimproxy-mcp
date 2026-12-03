// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Helpers shared by the toolset acceptance tests: MCP server start, dev pipe, leak assertions, and the
/// <see cref="CanaryScope"/> that plants canary values in the working copy and removes them again.
/// </summary>
internal static class AcceptanceSupport
{
    public const int MaxMessageBytes = 16 * 1024 * 1024;
    public const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    public const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";
    public const string RevealMethod = IpcProtocol.DevMethodPrefix + "reveal";

    /// <summary>Whole canary values and the fragments that must never appear in any response.</summary>
    public static readonly string[] CanaryFragments = ["Canary Client SA", "Canary Tower", "1 rue du Canari 75001 Paris", "Jean Canari", "canar", "bimproxy-test"];

    public static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    public static string Key(string step) => "acceptance-" + step + "-" + Guid.NewGuid().ToString("N");

    public static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    public static string UndoId(JsonElement write) =>
        write.TryGetProperty("data", out JsonElement data) && data.TryGetProperty("undo", out JsonElement undo) && undo.TryGetProperty("callId", out JsonElement callId)
            ? callId.GetString()!
            : throw new InvalidOperationException("The write response holds no undo call id: " + write.GetRawText());

    /// <summary>Returns the first error code of a BIMproxy error response, or null.</summary>
    public static string? ErrorCode(string text)
    {
        Match match = Regex.Match(text, "\"code\"\\s*:\\s*\"([a-z_]+)\"");
        return match.Success ? match.Groups[1].Value : null;
    }

    public static void AssertNoCanary(string text, string? tool = null)
    {
        foreach (string fragment in CanaryFragments)
        {
            text.Should().NotContainEquivalentOf(fragment, "no AI response may contain a canary ({0})", tool ?? "response");
        }
    }

    /// <summary>Calls a tool, asserts it succeeded and that its raw text holds no canary, and returns the parsed response.</summary>
    public static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        AssertNoCanary(text, tool);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>Calls an optional write tool through the write gateway (a fresh idempotency key unless given), leak-checked.</summary>
    public static async Task<JsonElement> WriteJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallJsonAsync(client, "run_write_tool", Gateway(tool, arguments));
    }

    /// <summary>Calls an optional read tool through the read gateway, leak-checked.</summary>
    public static Task<JsonElement> ReadJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallJsonAsync(client, "run_tool", Gateway(tool, arguments));

    public static async Task<List<long>> IdsAsync(McpClient client, string category, int limit = 500)
    {
        JsonElement result = await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["fields"] = Array.Empty<string>(), ["limit"] = limit });
        return result.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToList();
    }

    public static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

    /// <summary>Replaces the allowed folders of the settings and returns the previous list as raw JSON.</summary>
    public static async Task<string> SetFoldersAsync(ClientSession dev, string foldersJson)
    {
        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();
        _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + foldersJson + "}"), Ct);
        return previousFolders;
    }

    public static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, Ct);
    }

    public static Task<McpClient> StartServerAsync()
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

/// <summary>
/// Plants the canary values in the working copy (Project Information and a level through BIMproxy and the dev pipe, a wall
/// comment through <c>set_parameters</c>) and removes them again on dispose: every BIMproxy write is undone with
/// <c>undo_action</c> (so the previous Project Information values come back exactly), the level is deleted, the model saved.
/// </summary>
internal sealed class CanaryScope : IAsyncDisposable
{
    private readonly McpClient _client;
    private readonly ClientSession _dev;
    private readonly List<string> _undoIds = [];
    private long _levelId;

    public CanaryScope(McpClient client, ClientSession dev)
    {
        _client = client;
        _dev = dev;
    }

    /// <summary>Plants the canaries; <paramref name="wallId"/> (when not null) gets a canary comment.</summary>
    public async Task SetupAsync(long? wallId)
    {
        // Setup responses may echo the values on purpose: they are not leak-checked, every later response is.
        JsonElement info = await RawAsync("run_write_tool", AcceptanceSupport.Gateway("set_project_info", new()
        {
            ["name"] = "Canary Tower",
            ["clientName"] = "Canary Client SA",
            ["address"] = "1 rue du Canari 75001 Paris",
            ["author"] = "Jean Canari",
            ["idempotencyKey"] = AcceptanceSupport.Key("canary-info"),
        }));
        if (info.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean())
        {
            _undoIds.Add(AcceptanceSupport.UndoId(info));
        }

        JsonElement level = await _dev.Connection.SendRequestAsync(
            AcceptanceSupport.MutateLevelMethod,
            AcceptanceSupport.Json("{\"action\":\"create\",\"name\":\"L01 Canary Tower\",\"elevationMetres\":40.0}"),
            AcceptanceSupport.Ct);
        _levelId = level.GetProperty("id").GetInt64();

        if (wallId is { } wall)
        {
            JsonElement comment = await RawAsync("set_parameters", new()
            {
                ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = wall, ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = "Canary Tower comment" } },
                ["idempotencyKey"] = AcceptanceSupport.Key("canary-comment"),
            });
            _undoIds.Add(AcceptanceSupport.UndoId(comment));
        }

        // A read harvests the sensitive values: from here on the AI only sees aliases.
        _ = await AcceptanceSupport.CallJsonAsync(_client, "list_levels", new());
    }

    public async ValueTask DisposeAsync()
    {
        for (int i = _undoIds.Count - 1; i >= 0; i--)
        {
            CallToolResult undo = await _client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = _undoIds[i], ["idempotencyKey"] = AcceptanceSupport.Key("canary-undo-" + i) },
                cancellationToken: AcceptanceSupport.Ct);
            undo.IsError.Should().NotBe(true, "restoring the canary state: " + AcceptanceSupport.Text(undo));
        }

        _undoIds.Clear();
        if (_levelId != 0)
        {
            _ = await _dev.Connection.SendRequestAsync(
                AcceptanceSupport.MutateLevelMethod,
                AcceptanceSupport.Json("{\"action\":\"delete\",\"id\":" + _levelId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}"),
                AcceptanceSupport.Ct);
            _levelId = 0;
        }

        await AcceptanceSupport.SaveAsync(_dev);
    }

    private async Task<JsonElement> RawAsync(string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await _client.CallToolRoutedAsync(tool, arguments, cancellationToken: AcceptanceSupport.Ct);
        string text = AcceptanceSupport.Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
