// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Analysis;

/// <summary>
/// The filters of <c>qa_check</c> 'warnings': elements, zone and failure names. They combine (and). Pure: the box of an
/// element is read through a function, once per element.
/// </summary>
public sealed class WarningFilter
{
    /// <summary>Maximum number of ids of the <c>ids</c> filter.</summary>
    public const int MaxIds = 500;

    private readonly HashSet<long>? _ids;
    private readonly HashSet<string>? _names;
    private readonly AnalysisBox? _zone;
    private readonly Func<long, AnalysisBox?> _boxOf;
    private readonly Dictionary<long, AnalysisBox?> _boxes = [];

    /// <summary>Initializes a new instance.</summary>
    /// <param name="ids">Elements: a warning matches when it involves at least one, or null</param>
    /// <param name="zone">Zone: a warning matches when the box of one of its elements touches it, or null</param>
    /// <param name="failureNames">Canonical failure names, or null</param>
    /// <param name="boxOf">Bounding box of an element in the frame of <paramref name="zone"/>, or null when it has none</param>
    public WarningFilter(IEnumerable<long>? ids, AnalysisBox? zone, IEnumerable<string>? failureNames, Func<long, AnalysisBox?> boxOf)
    {
        _ids = ids is null ? null : [.. ids];
        _names = failureNames is null ? null : new HashSet<string>(failureNames, StringComparer.Ordinal);
        _zone = zone;
        _boxOf = boxOf ?? throw new ArgumentNullException(nameof(boxOf));
    }

    /// <summary>Gets a value indicating whether no filter is set.</summary>
    public bool IsEmpty => _ids is null && _names is null && _zone is null;

    /// <summary>Checks the number of ids and that they are positive.</summary>
    public static void ValidateIds(IReadOnlyList<long>? ids)
    {
        if (ids is null)
        {
            return;
        }

        if (ids.Count is < 1 or > MaxIds || ids.Any(id => id <= 0))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' takes 1 to 500 element ids.", "Pass the ids of the elements whose warnings you want.");
        }
    }

    /// <summary>Builds the zone from two opposite corners, given in any order (a flat box is a valid zone).</summary>
    public static AnalysisBox ZoneOf((double X, double Y, double Z) first, (double X, double Y, double Z) second) =>
        new(0, Math.Min(first.X, second.X), Math.Min(first.Y, second.Y), Math.Min(first.Z, second.Z), Math.Max(first.X, second.X), Math.Max(first.Y, second.Y), Math.Max(first.Z, second.Z));

    /// <summary>Tells whether a warning passes every filter that is set.</summary>
    /// <param name="failureName">Name of the failure, or null when it has none</param>
    /// <param name="elementIds">All the elements of the warning</param>
    public bool Matches(string? failureName, IReadOnlyList<long> elementIds)
    {
        if (_names is not null && (failureName is null || !_names.Contains(failureName)))
        {
            return false;
        }

        if (_ids is not null && !elementIds.Any(_ids.Contains))
        {
            return false;
        }

        return _zone is not { } zone || elementIds.Any(id => BoxOf(id) is { } box && Touches(zone, box));
    }

    private static bool Touches(AnalysisBox a, AnalysisBox b) =>
        a.MinX <= b.MaxX && b.MinX <= a.MaxX && a.MinY <= b.MaxY && b.MinY <= a.MaxY && a.MinZ <= b.MaxZ && b.MinZ <= a.MaxZ;

    private AnalysisBox? BoxOf(long id)
    {
        if (!_boxes.TryGetValue(id, out AnalysisBox? box))
        {
            box = _boxOf(id);
            _boxes[id] = box;
        }

        return box;
    }
}
