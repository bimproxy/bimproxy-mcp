// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class LineStyleAliasTests
{
    [Fact]
    public void Aliases_in_style_and_pattern_names_are_restored_before_the_plan_runs()
    {
        var table = new AliasTable();
        string project = table.GetOrAdd("Canary Tower", Aliases.Project);
        var egress = new EgressFilter(PrivacyLevel.Protected, table);
        var request = new ManageLineStylesRequest
        {
            Operations =
            [
                new LineStyleOperation { Op = "create_pattern", Name = project + " dashed", Segments = [new LineSegmentSpec { Kind = "dash", Length = 0.005 }, new LineSegmentSpec { Kind = "space", Length = 0.002 }] },
                new LineStyleOperation { Op = "update_style", Name = project + " wall", NewName = project + " fire", Pattern = project + " dashed", Color = "#FF0000" },
                new LineStyleOperation { Op = "delete_style", Name = project + " old", ReplaceWith = project + " fire" },
            ],
        };

        ManageLineStylesRequest result = AliasRehydrator.Rehydrate(request, ContractsJsonContext.Default.ManageLineStylesRequest, egress);

        result.Operations[0].Name.Should().Be("Canary Tower dashed");
        result.Operations[1].Name.Should().Be("Canary Tower wall");
        result.Operations[1].NewName.Should().Be("Canary Tower fire");
        result.Operations[1].Pattern.Should().Be("Canary Tower dashed");
        result.Operations[1].Color.Should().Be("#FF0000");
        result.Operations[2].ReplaceWith.Should().Be("Canary Tower fire");
    }
}
