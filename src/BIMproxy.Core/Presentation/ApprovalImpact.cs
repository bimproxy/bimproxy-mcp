// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;

namespace BIMproxy.Core.Presentation;

/// <summary>What a pending write does to elements.</summary>
public enum ImpactKind
{
    /// <summary>Elements are created.</summary>
    Created,

    /// <summary>Elements are modified.</summary>
    Modified,

    /// <summary>Elements are deleted.</summary>
    Deleted,
}

/// <summary>One non-zero part of the impact of a write.</summary>
/// <param name="Kind">What happens</param>
/// <param name="Count">How many elements (always positive)</param>
public readonly record struct ImpactPart(ImpactKind Kind, int Count);

/// <summary>
/// Pure building blocks of the natural sentence of an approval card ("3 elements will be modified and 1 deleted"):
/// zero parts are left out, and the words (singular, plural, agreement) come from the caller's language through a
/// renderer.
/// </summary>
public static class ApprovalImpact
{
    /// <summary>Gets the non-zero parts in the order created, modified, deleted. Negative counts count as zero.</summary>
    public static IReadOnlyList<ImpactPart> Parts(int created, int modified, int deleted)
    {
        var parts = new List<ImpactPart>(3);
        if (created > 0)
        {
            parts.Add(new ImpactPart(ImpactKind.Created, created));
        }

        if (modified > 0)
        {
            parts.Add(new ImpactPart(ImpactKind.Modified, modified));
        }

        if (deleted > 0)
        {
            parts.Add(new ImpactPart(ImpactKind.Deleted, deleted));
        }

        return parts;
    }

    /// <summary>
    /// Joins the rendered parts: "a, b and c". The first part carries the subject, the next ones only the count and
    /// the verb.
    /// </summary>
    public static string Compose(IReadOnlyList<ImpactPart> parts, Func<ImpactPart, bool, string> render, string separator, string lastSeparator)
    {
        if (parts is null)
        {
            throw new ArgumentNullException(nameof(parts));
        }

        if (render is null)
        {
            throw new ArgumentNullException(nameof(render));
        }

        var text = new StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                _ = text.Append(i == parts.Count - 1 ? lastSeparator : separator);
            }

            _ = text.Append(render(parts[i], i == 0));
        }

        return text.ToString();
    }
}
