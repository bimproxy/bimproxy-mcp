// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Model;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

public sealed class VerificationFactsTests
{
    [Fact]
    public void Facts_are_plain_immutable_records_that_compare_by_value()
    {
        var wall = new WallFact(1, 2, 3, 0, 0, 5, 0, 0, 3, 0.2, true, false, true);
        var candidate = new DuplicateCandidate(1, 2, 3, true, 0, 0, 0, 5, 0, 0, 0);
        var facts = new VerificationFacts(
            [wall],
            [],
            [new GridFact(9, 1, 0)],
            [new RoomFact(4, true, 12.5)],
            [new HostedFact(5, false)],
            [new LevelBasedFact(6, true)],
            [candidate],
            [],
            [new RevitWarningFact("warning", [1], new ModelText("w", false))],
            [new SampleFact("sampled", null, 200, 1500)],
            1);

        facts.TouchedWalls[0].Should().Be(new WallFact(1, 2, 3, 0, 0, 5, 0, 0, 3, 0.2, true, false, true));
        (wall with { JoinedAtStart = true }).Should().NotBe(wall);
        facts.ExaminedCount.Should().Be(1);
        facts.TouchedDuplicateCandidates[0].Should().Be(candidate);
    }
}
