// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Server.Tests;

public sealed class ServerInstructionsTests
{
    // Snake-case words of the instructions that are values or warning codes, not tool names.
    private static readonly string[] NotTools = ["last_write", "active_document_changed"];

    [Fact]
    public void Every_tool_the_instructions_name_exists()
    {
        string[] named = Regex.Matches(ServerInstructions.Text, @"\b[a-z]+(?:_[a-z0-9]+)+\b")
            .Select(m => m.Value)
            .Distinct()
            .Except(NotTools)
            .ToArray();

        named.Should().NotBeEmpty();
        named.Except(ToolCatalog.All.Select(t => t.Name)).Should().BeEmpty("the AI must never be told to call a tool that does not exist");
    }

    [Fact]
    public void After_modelling_the_ai_always_runs_the_quality_check_and_cuts_a_section_only_when_the_vertical_matters()
    {
        ServerInstructions.Text.Should()
            .Contain("After modelling")
            .And.Contain("Always: read back what you made")
            .And.Contain("qa_check with 'last_write'")
            .And.Contain("When the vertical matters, also cut a section with create_section")
            .And.Contain("without 'permanent'")
            .And.Contain("One section per request")
            .And.Contain("No section when the plan is enough")
            .And.Contain("run the checks together in one turn")
            .And.Contain("Never keep a view or a section only to check");
    }
}
