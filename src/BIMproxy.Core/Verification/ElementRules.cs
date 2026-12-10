// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Verification;

/// <summary>`room_not_enclosed`: a touched room is placed but has no area.</summary>
internal static class RoomNotEnclosedRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts) =>
        facts.TouchedRooms.Where(r => r.IsPlaced && !(r.Area > VerificationTolerances.RoomMinArea)).Select(r => new Finding([r.Id])).ToList();
}

/// <summary>`room_not_placed`: a touched room has no location.</summary>
internal static class RoomNotPlacedRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts) =>
        facts.TouchedRooms.Where(r => !r.IsPlaced).Select(r => new Finding([r.Id])).ToList();
}

/// <summary>`host_missing`: a touched hosted instance has no host.</summary>
internal static class HostMissingRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts) =>
        facts.TouchedHosted.Where(h => !h.HasHost).Select(h => new Finding([h.Id])).ToList();
}

/// <summary>`no_level`: a touched level-based element has no level.</summary>
internal static class NoLevelRule
{
    public static IReadOnlyList<Finding> Find(VerificationFacts facts) =>
        facts.TouchedLevelBased.Where(e => !e.HasLevel).Select(e => new Finding([e.Id])).ToList();
}
