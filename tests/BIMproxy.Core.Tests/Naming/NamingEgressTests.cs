// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Naming;

/// <summary>Names and proposals of <c>check_naming</c> go through the egress filter: a sensitive value stays an alias, also inside a proposed name.</summary>
public sealed class NamingEgressTests
{
    private const string Project = "Canary Tower";

    [Fact]
    public void A_proposal_built_from_a_name_holding_a_sensitive_value_is_aliased_and_rehydrates()
    {
        var names = new List<NameCandidate>
        {
            new(1, Project + " Plan 1", "s"),
            new(2, Project + " Plan 2", "s"),
            new(3, Project + " Plan 3", "s"),
            new(4, Project + " PLAN 4", "s"),
        };
        NamingAnalysis analysis = NamingAnalyzer.Analyze(names);
        NameOutlier outlier = analysis.Outliers.Single();
        outlier.Proposal.Should().Be(Project + " Plan 4");

        var aliases = new AliasTable();
        _ = aliases.GetOrAdd(Project, Aliases.Project);
        var filter = new EgressFilter(PrivacyLevel.Protected, aliases);
        var result = new CheckNamingResult(
            [new NamingGroup("views", "FloorPlan", analysis.Count, analysis.ConformingCount, analysis.Status, new ModelText(analysis.Pattern!, false, DataClass.Technical))],
            [
                new NamingOutlier(
                    new ElementRef(4, "u4"),
                    "views",
                    "FloorPlan",
                    new ModelText(outlier.Name, false, DataClass.Technical),
                    outlier.Reasons,
                    new ModelText(outlier.Proposal!, false, DataClass.Technical)),
            ],
            1,
            null,
            false);
        var response = new ToolResponse<CheckNamingResult>(
            result,
            new DocumentRef("doc", new ModelText("model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "doc.e.0",
            null,
            CheckNamingTool.Descriptor.UntrustedFields,
            []);

        string json = filter.Success(response, ContractsJsonContext.Default.ToolResponseCheckNamingResult).Content.Single().Text!;

        json.Should().NotContainEquivalentOf(Project);
        JsonElement item = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("items")[0];
        item.GetProperty("name").GetString().Should().Be("PROJECT_1 PLAN 4");
        string proposed = item.GetProperty("proposedName").GetString()!;
        proposed.Should().Be("PROJECT_1 Plan 4");
        aliases.Rehydrate(proposed).Should().Be(Project + " Plan 4");
    }
}
