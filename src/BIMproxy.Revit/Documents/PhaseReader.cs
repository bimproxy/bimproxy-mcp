// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Shared reader for <see cref="Phase"/> elements in chronological sequence order, used by <c>list_phases</c>
/// and <c>get_model_overview</c>. Main thread only.
/// </summary>
internal static class PhaseReader
{
    /// <summary>Reads all phases of <paramref name="document"/> in chronological sequence order (1-based).</summary>
    /// <param name="document">The document.</param>
    /// <returns>Phases paired with their 1-based sequence position.</returns>
    public static List<(Phase Phase, int Sequence)> ReadInSequenceOrder(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        // Document.Phases is already in chronological sequence order.
        var phases = new List<(Phase Phase, int Sequence)>();
        int sequence = 1;
        foreach (Phase phase in document.Phases)
        {
            phases.Add((phase, sequence++));
        }

        return phases;
    }
}
