// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Expert;

namespace BIMproxy.Contracts.Tests;

/// <summary>The arguments and the result of <c>execute_csharp</c> after ADR 0037 section 3: input, failures, changes.</summary>
public sealed class ExecuteCsharpContractTests
{
    [Fact]
    public void The_input_is_a_json_object_the_ai_can_send()
    {
        const string Json = """{"code":"ctx.Log(1);","purpose":"p","mode":"read","input":{"names":["PROJECT_1"],"n":3,"deep":{"a":true}}}""";

        ExecuteCsharpRequest request = JsonSerializer.Deserialize(Json, ContractsJsonContext.Default.ExecuteCsharpRequest)!;

        request.Input.Should().NotBeNull();
        request.Input!.Keys.Should().BeEquivalentTo("names", "n", "deep");
        request.Input["n"].GetInt32().Should().Be(3);
    }

    [Fact]
    public void A_request_inherits_the_standard_warning_arguments()
    {
        const string Json = """{"code":"x","purpose":"p","mode":"write","onWarning":"rollback","acceptWarnings":["OverlapFailures.WallsOverlap"]}""";

        ExecuteCsharpRequest request = JsonSerializer.Deserialize(Json, ContractsJsonContext.Default.ExecuteCsharpRequest)!;

        request.OnWarning.Should().Be("rollback");
        request.AcceptWarnings.Should().Equal("OverlapFailures.WallsOverlap");
    }

    [Fact]
    public void The_input_limit_is_256_kilobytes_and_the_compiled_request_carries_its_text()
    {
        ExecuteCsharpTool.MaxInputBytes.Should().Be(256 * 1024);

        var compiled = new ExecuteCsharpCompiledRequest
        {
            Code = "c",
            Purpose = "p",
            Mode = "read",
            TimeoutSeconds = 30,
            Assembly = "AA==",
            Seal = "s",
            InputJson = """{"a":"PROJECT_1"}""",
        };
        string json = JsonSerializer.Serialize(compiled, ContractsJsonContext.Default.ExecuteCsharpCompiledRequest);

        JsonSerializer.Deserialize(json, ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!.InputJson.Should().Be("""{"a":"PROJECT_1"}""");
    }

    [Fact]
    public void The_result_lists_failures_and_changes_by_category()
    {
        var result = new ExecuteCsharpResult("write", true, true, "trusted", 12, null, 0, [], [])
        {
            Failures =
            [
                new ScriptFailure("Warning", "11111111-1111-1111-1111-111111111111", "OverlapFailures.WallsOverlap", new ModelText("Highlighted walls overlap.", false, DataClass.FreeText, isFiltered: true), [10, 11], "kept"),
                new ScriptFailure("Error", "22222222-2222-2222-2222-222222222222", null, new ModelText("Cannot do it.", false, DataClass.FreeText, isFiltered: true), [], "rolled_back"),
            ],
            Changes = [new ScriptCategoryChange("OST_Walls", 2, 0, 1), new ScriptCategoryChange("OST_Doors", 1, 0, 0)],
        };

        // Model text is only ever written by the egress filter: the failures are checked as objects, the changes as JSON.
        result.Failures.Select(f => (f.Severity, f.FailureName, f.Action)).Should().Equal(
            ("Warning", "OverlapFailures.WallsOverlap", "kept"),
            ("Error", null, "rolled_back"));
        result.Failures[0].ElementIds.Should().Equal(10, 11);
        result.Failures[0].Text.Class.Should().Be(DataClass.FreeText);
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result.Changes, ContractsJsonContext.Default.IReadOnlyListScriptCategoryChange));
        JsonElement walls = json.RootElement[0];
        walls.GetProperty("category").GetString().Should().Be("OST_Walls");
        walls.GetProperty("created").GetInt32().Should().Be(2);
        walls.GetProperty("modified").GetInt32().Should().Be(0);
        walls.GetProperty("deleted").GetInt32().Should().Be(1);
    }

    [Fact]
    public void A_result_without_failures_or_changes_has_empty_lists()
    {
        var result = new ExecuteCsharpResult("read", true, true, "approved", 1, null, 0, [], []);

        result.Failures.Should().BeEmpty();
        result.Changes.Should().BeEmpty();
    }

    [Fact]
    public void The_text_of_a_failure_is_declared_as_free_text()
    {
        IReadOnlyList<ModelField> fields = ExecuteCsharpTool.Descriptor.ModelFields;

        fields.Should().Contain(f => f.Path == "data.data.failures[].text" && f.Class == DataClass.FreeText);
        fields.Should().Contain(f => f.Path == "data.data.result");
    }

    [Fact]
    public void The_description_tells_about_feet_radians_and_the_metre_helpers()
    {
        string[] described = typeof(ExecuteCsharpRequest).GetProperty(nameof(ExecuteCsharpRequest.Code))!
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), inherit: false)
            .Cast<System.ComponentModel.DescriptionAttribute>()
            .Select(a => a.Description)
            .ToArray();

        described.Should().ContainSingle().Which.Should().Contain("feet and radians").And.Contain("ctx.Metres").And.Contain("ctx.Degrees");
        ExecuteCsharpTool.Descriptor.Description.Should().Contain("failures").And.Contain("changes");
    }
}
