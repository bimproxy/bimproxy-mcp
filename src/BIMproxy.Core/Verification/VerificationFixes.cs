// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Verification;

/// <summary>The constant `fix` sentence of each code (ADR 0031 section 3). Written by BIMproxy, nothing from the model.</summary>
public static class VerificationFixes
{
    /// <summary>Longest allowed sentence.</summary>
    public const int MaxLength = 120;

    private static readonly Dictionary<string, string> Texts = new()
    {
        [WriteCheckCodes.RevitWarning] = "Read the Revit warning; if the result is wrong, call undo_action, otherwise ignore it.",
        [WriteCheckCodes.Duplicate] = "These elements sit at the same place: keep one and remove the others with delete_elements.",
        [WriteCheckCodes.Overlap] = "These walls overlap on one line: remove the extra one with delete_elements or redraw it with create_wall.",
        [WriteCheckCodes.WallEndNearMiss] = "This wall end stops short of another wall: redraw it to reach that wall, or say the gap is intended.",
        [WriteCheckCodes.OffAxis] = "This wall is slightly off its grid direction: redraw it exactly along the grid with create_wall.",
        [WriteCheckCodes.RoomNotEnclosed] = "The room has no area: close its boundary (walls, create_room_separator), then place the room again.",
        [WriteCheckCodes.RoomNotPlaced] = "The room has no location: place it in a closed area with create_rooms_in_closed_areas.",
        [WriteCheckCodes.HostMissing] = "This door or window has no host: place it again in a wall with place_hosted_instance.",
        [WriteCheckCodes.NoLevel] = "This element has no level: give it one with set_parameters, or list such elements with qa_check.",
        [WriteCheckCodes.OffCharter] = "Use a type allowed by the practice charter (get_project_rules).",
    };

    /// <summary>Gets the sentence of a code.</summary>
    /// <param name="code">A code of <see cref="WriteCheckCodes"/>.</param>
    /// <returns>The sentence.</returns>
    public static string For(string code) => Texts[code];
}
