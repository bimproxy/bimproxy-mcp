// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end integration tests for <c>list_links</c> against Revit 2027.
/// Expected link in <c>BIMproxy-Test-Levels.rvt</c>: <c>BIMproxy-Test-Link.rvt</c>, loaded, non-nested,
/// translated by (10, 5, 2) m and rotated by 30 degrees (pi/6 rad) around Z.
/// </summary>
public sealed class ListLinksInRevitTests
{
    private const double Tolerance = 1e-6;
    private static readonly double ExpectedCos = Math.Cos(Math.PI / 6.0);
    private static readonly double ExpectedSin = Math.Sin(Math.PI / 6.0);

    [Fact]
    public async Task Lists_generated_revit_link_loaded_with_exact_transform_and_aliased_name()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_links", new Dictionary<string, object?>());
        string raw = response.GetRawText();

        // Anonymization: both document title and link name are FilePath -> FILE_n, never paths or .rvt names.
        string title = response.GetProperty("document").GetProperty("title").GetString()!;
        title.Should().MatchRegex("^FILE_[0-9]+$");
        raw.Should().NotContainEquivalentOf(".rvt");
        raw.Should().NotContainEquivalentOf("BIMproxy-Test-");
        raw.Should().NotContain(":\\");
        response.GetProperty("privacy").GetString().Should().Be("protected");

        response.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        response.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
        string[] untrusted = response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()!).ToArray();
        untrusted.Should().Contain("document.title").And.Contain("data.items[].name");

        JsonElement data = response.GetProperty("data");
        Assert.SkipUnless(data.GetProperty("totalCount").GetInt32() > 0, "Link test requires a model with BIMproxy-Test-Link.rvt (Levels or Building, not Offset).");
        data.GetProperty("totalCount").GetInt32().Should().Be(1);
        JsonElement[] items = data.GetProperty("items").EnumerateArray().ToArray();
        items.Should().ContainSingle();

        JsonElement link = items[0];
        link.GetProperty("kind").GetString().Should().Be("revit");
        link.GetProperty("instance").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
        link.GetProperty("instance").GetProperty("uniqueId").GetString().Should().NotBeNullOrWhiteSpace();
        link.GetProperty("type").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
        link.GetProperty("type").GetProperty("uniqueId").GetString().Should().NotBeNullOrWhiteSpace();

        string linkName = link.GetProperty("name").GetString()!;
        linkName.Should().MatchRegex("^FILE_[0-9]+$");
        linkName.Should().NotBe(title);

        link.GetProperty("loadState").GetString().Should().Be("loaded");
        link.GetProperty("isNested").GetBoolean().Should().BeFalse();

        JsonElement transform = link.GetProperty("transform");
        double[] origin = ReadVector(transform.GetProperty("origin"));
        double[] basisX = ReadVector(transform.GetProperty("basisX"));
        double[] basisY = ReadVector(transform.GetProperty("basisY"));
        double[] basisZ = ReadVector(transform.GetProperty("basisZ"));

        AssertVectorApproximately(origin, 10.0, 5.0, 2.0);
        AssertVectorApproximately(basisX, ExpectedCos, ExpectedSin, 0.0);
        AssertVectorApproximately(basisY, -ExpectedSin, ExpectedCos, 0.0);
        AssertVectorApproximately(basisZ, 0.0, 0.0, 1.0);

        // CAD-only properties must be omitted on Revit links.
        link.TryGetProperty("isLinked", out _).Should().BeFalse();
        link.TryGetProperty("viewSpecific", out _).Should().BeFalse();
        link.TryGetProperty("ownerView", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Filters_by_kind_and_rejects_unknown_kind()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement revitOnly = await CallAsync(client, "list_links", new Dictionary<string, object?> { ["kind"] = "revit" });
        Assert.SkipUnless(revitOnly.GetProperty("data").GetProperty("totalCount").GetInt32() > 0, "Link filter test requires a model with BIMproxy-Test-Link.rvt (Levels or Building, not Offset).");
        revitOnly.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(1);
        revitOnly.GetProperty("data").GetProperty("items")[0].GetProperty("kind").GetString().Should().Be("revit");

        JsonElement cadOnly = await CallAsync(client, "list_links", new Dictionary<string, object?> { ["kind"] = "cad" });
        cadOnly.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(0);
        cadOnly.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(0);

        CallToolResult invalid = await client.CallToolRoutedAsync(
            "list_links",
            new Dictionary<string, object?> { ["kind"] = "ifc" },
            cancellationToken: TestContext.Current.CancellationToken);
        invalid.IsError.Should().BeTrue();
        string errorText = invalid.Content.OfType<TextContentBlock>().Single().Text;
        using JsonDocument errorDoc = JsonDocument.Parse(errorText);
        JsonElement error = errorDoc.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("invalid_arguments");
        error.GetProperty("hint").GetString().Should().Contain("revit").And.Contain("cad");
    }

    private static double[] ReadVector(JsonElement element) =>
        element.EnumerateArray().Select(v => v.GetDouble()).ToArray();

    private static void AssertVectorApproximately(double[] actual, double x, double y, double z)
    {
        actual.Should().HaveCount(3);
        actual[0].Should().BeApproximately(x, Tolerance);
        actual[1].Should().BeApproximately(y, Tolerance);
        actual[2].Should().BeApproximately(z, Tolerance);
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
