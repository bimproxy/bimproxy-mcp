// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Documents;

/// <summary>A user workset of a workshared file, read from its header.</summary>
public sealed record WorksetChoice(int Id, string Name);

/// <summary>Chooses the worksets <c>open_document</c> opens.</summary>
public static class OpenWorksetSelection
{
    /// <summary>Maximum number of worksets one call names.</summary>
    public const int MaxNames = 100;

    /// <summary>Checks the arguments that exist before the file is read.</summary>
    public static void CheckArguments(IReadOnlyList<string>? names, bool? openAll, bool workshared)
    {
        if (names is null)
        {
            return;
        }

        if (names.Count == 0 || names.Count > MaxNames || names.Any(string.IsNullOrWhiteSpace))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'worksets' needs 1 to " + MaxNames + " workset names.", "Name the worksets to open, or omit 'worksets'.");
        }

        if (openAll == true)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'worksets' and 'openAllWorksets' contradict each other.", "Use one of them.");
        }

        if (!workshared)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The file is not workshared: it has no worksets to choose.", "Remove 'worksets'.");
        }
    }

    /// <summary>Gives the ids of the named worksets, or refuses with the names the file has.</summary>
    public static IReadOnlyList<int> Resolve(IReadOnlyList<string> names, IReadOnlyList<WorksetChoice> available)
    {
        var ids = new List<int>();
        var unknown = new List<string>();
        foreach (string raw in names)
        {
            string name = raw.Trim();
            WorksetChoice? found = available.FirstOrDefault(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found is null)
            {
                unknown.Add(name);
            }
            else if (!ids.Contains(found.Id))
            {
                ids.Add(found.Id);
            }
        }

        if (unknown.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                unknown.Count + " workset name(s) are not in the file.",
                "Use names from the file's worksets, as listed in 'available'.",
                ErrorDetails.Technical(("unknown", string.Join(", ", unknown.Take(10))), ("available", string.Join(", ", available.Select(w => w.Name).Take(30)))));
        }

        return ids;
    }
}
