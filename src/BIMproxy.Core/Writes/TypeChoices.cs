// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BIMproxy.Core.Writes;

/// <summary>Lists the types an argument accepts, for the details of a refusal.</summary>
public static class TypeChoices
{
    /// <summary>Most types listed; the rest are counted.</summary>
    public const int MaxListed = 50;

    /// <summary>Formats the types as <c>Name (id N)</c>, comma-separated, or <c>(none)</c>.</summary>
    public static string Format(IReadOnlyList<(string Name, long Id)> types)
    {
        if (types is null)
        {
            throw new ArgumentNullException(nameof(types));
        }

        if (types.Count == 0)
        {
            return "(none)";
        }

        string listed = string.Join(
            ", ",
            types.Take(MaxListed).Select(static t => string.Format(CultureInfo.InvariantCulture, "{0} (id {1})", t.Name, t.Id)));
        return types.Count > MaxListed
            ? listed + string.Format(CultureInfo.InvariantCulture, " (+{0} more)", types.Count - MaxListed)
            : listed;
    }
}
