// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Server.Tests;

public sealed class ServerInstructionsTests
{
    // Snake-case words of the instructions that are values or warning codes, not tool names.
    private static readonly string[] NotTools = ["active_document_changed", "approved_in_revit", "confirmed_in_chat", "own_elements"];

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
    public void After_modelling_the_ai_relies_on_the_write_check_and_cuts_a_section_only_when_the_vertical_matters()
    {
        // ADR 0031 section 8 supersedes the read back and the qa_check after modelling: every write returns its check.
        ServerInstructions.Text.Should()
            .Contain("After modelling")
            .And.Contain("Every write returns `check`")
            .And.Contain("fix each issue with its `fix` before you finish")
            .And.Contain("do not re-read the model or run `qa_check` only to verify a write")
            .And.Contain("When the vertical matters, also cut a section with create_section")
            .And.Contain("without 'permanent'")
            .And.Contain("One section per request")
            .And.Contain("No section when the plan is enough")
            .And.Contain("Never keep a view or a section only to check");
        ServerInstructions.Text.Should().NotContain("qa_check with 'last_write'");
    }

    [Fact]
    public void Naming_questions_lead_to_check_naming()
    {
        // The AI counted naming outliers by eye from list_views instead of running check_naming.
        ServerInstructions.Text.Should().Contain("naming checks with check_naming");
        BIMproxy.Contracts.Tools.Views.ListViewsTool.Descriptor.Description.Should().Contain("run_tool check_naming");
    }

    [Fact]
    public void The_instructions_are_shorter_than_before_the_write_check()
    {
        // Length of ServerInstructions.Text before the write check.
        const int LengthBeforeWriteCheck = 3524;

        ServerInstructions.Text.Length.Should().BeLessThan(LengthBeforeWriteCheck);
    }
}
