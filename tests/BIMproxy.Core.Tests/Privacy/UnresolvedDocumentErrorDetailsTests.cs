// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>Details of an error raised before the document is resolved: masked, except the JSON path of an invalid argument.</summary>
public sealed class UnresolvedDocumentErrorDetailsTests
{
    private static string Render(IReadOnlyDictionary<string, ModelText> details)
    {
        ToolCallResult result = EgressFilter.ForServer().Error(
            new ToolError(ErrorCodes.InvalidArguments, "Invalid.", "Fix it.", details, "c1"));
        return result.Content[0].Text!;
    }

    [Theory]
    [InlineData("$")]
    [InlineData("$.modelVersion")]
    [InlineData("$.items[3].id")]
    [InlineData("$[0]")]
    public void A_technical_json_path_of_the_request_reaches_the_ai(string path)
    {
        IReadOnlyDictionary<string, ModelText> details = ErrorDetails.ForUnresolvedDocument(ErrorDetails.Technical(("path", path)));

        Render(details).Should().Contain("\"path\":\"" + path + "\"").And.NotContain("MASKED");
    }

    [Theory]
    [InlineData("Villa Dupont")]
    [InlineData("$.name with text")]
    [InlineData("$.a\n")]
    [InlineData("$['Jean Dupont']")]
    [InlineData("$.modelVersion; Jean Dupont")]
    public void Any_other_detail_stays_masked(string value)
    {
        IReadOnlyDictionary<string, ModelText> details = ErrorDetails.ForUnresolvedDocument(ErrorDetails.Technical(("name", value)));

        string json = Render(details);
        json.Should().Contain("[MASKED:FreeText:").And.NotContain("Dupont");
    }

    [Fact]
    public void A_path_shaped_value_that_is_not_technical_stays_masked()
    {
        var details = new Dictionary<string, ModelText> { ["path"] = new("$.modelVersion", false, DataClass.FreeText) };

        Render(ErrorDetails.ForUnresolvedDocument(details)).Should().Contain("[MASKED:FreeText:14]");
    }
}
