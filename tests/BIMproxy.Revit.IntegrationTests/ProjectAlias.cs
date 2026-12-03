// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// The alias table is persistent and order dependent: the project name is not always PROJECT_1. Tests read the alias
/// the AI actually sees instead of assuming it.
/// </summary>
internal static class ProjectAlias
{
    /// <summary>The alias the AI sees for the project name (PROJECT_NAME of the Project Information element).</summary>
    public static async Task<string> ResolveAsync(McpClient client)
    {
        JsonElement info = await CallAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_ProjectInformation" },
            ["fields"] = Array.Empty<string>(),
            ["limit"] = 1,
        });
        long infoId = info.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement parameters = await CallAsync(client, "get_parameters", new Dictionary<string, object?>
        {
            ["id"] = infoId,
            ["parameters"] = new[] { "PROJECT_NAME" },
        });
        string alias = parameters.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "PROJECT_NAME")
            .GetProperty("value").GetString()!;
        alias.Should().NotContain("Canary Tower", "the project name is anonymized");
        alias.Should().MatchRegex("^PROJECT_[0-9]+$");
        return alias;
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
