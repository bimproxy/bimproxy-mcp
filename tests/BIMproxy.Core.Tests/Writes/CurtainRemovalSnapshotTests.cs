// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class CurtainRemovalSnapshotTests
{
    [Fact]
    public void A_snapshot_is_read_back_exactly_with_lines_mullions_and_panels()
    {
        var snapshot = new CurtainRemovalSnapshot(
            [new CurtainSnapshotLine(true, 1.5), new CurtainSnapshotLine(false, 2.1000000000000001)],
            [new CurtainSnapshotMullion(true, 1.5, 10.25, -3.125, 4.0, 4_503_599_627_370_496, true)],
            [new CurtainSnapshotPanel(0.1, 0.2, 0.3, 77), new CurtainSnapshotPanel(-1.5, 2.5, 3.5, 78)]);

        CurtainRemovalSnapshot back = CurtainRemovalSnapshot.Decode(snapshot.Encode());

        back.Should().BeEquivalentTo(snapshot);
    }

    [Fact]
    public void An_empty_snapshot_and_an_unknown_record_are_handled()
    {
        CurtainRemovalSnapshot.Decode(string.Empty).Lines.Should().BeEmpty();
        Action bad = () => CurtainRemovalSnapshot.Decode("X|1\n");
        bad.Should().Throw<FormatException>();
    }
}
