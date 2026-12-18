// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Geometry;

/// <summary>The rectangle of a wall opening, in metres along the wall and above its base.</summary>
/// <param name="From">Start along the wall</param>
/// <param name="To">End along the wall</param>
/// <param name="Bottom">Bottom above the base of the wall</param>
/// <param name="Top">Top above the base of the wall</param>
public sealed record WallOpeningRectangle(double From, double To, double Bottom, double Top);

/// <summary>Pure rules of <c>create_opening</c>: the arguments each kind takes and the rectangle of a wall opening.</summary>
public static class OpeningRules
{
    private const double MaxMetres = 10000;

    /// <summary>Checks that the arguments fit the kind: the ones it needs are given, the ones it does not use are not.</summary>
    /// <param name="request">The request</param>
    /// <returns>The rectangle of a wall opening, or null for the other kinds</returns>
    public static WallOpeningRectangle? Check(CreateOpeningRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        bool rectangle = request.From is not null || request.To is not null || request.Bottom is not null || request.Top is not null;
        switch (request.Kind)
        {
            case OpeningKinds.Wall:
                if (request.Profile is not null || request.BottomLevelId is not null || request.TopLevelId is not null)
                {
                    throw Invalid("'profile', 'bottomLevelId' and 'topLevelId' do not apply to a wall opening.", "A wall opening is a rectangle: 'from', 'to', 'bottom', 'top'.");
                }

                RequireHost(request, "a wall");
                return Rectangle(request);

            case OpeningKinds.Shaft:
                if (request.HostId is not null || rectangle)
                {
                    throw Invalid("'hostId', 'from', 'to', 'bottom' and 'top' do not apply to a shaft.", "A shaft takes 'profile', 'bottomLevelId' and 'topLevelId'.");
                }

                if (request.BottomLevelId is not > 0 || request.TopLevelId is not > 0)
                {
                    throw Invalid("A shaft needs 'bottomLevelId' and 'topLevelId'.", "Call list_levels and pass the ids of two levels, the top one above the bottom one.");
                }

                if (request.BottomLevelId == request.TopLevelId)
                {
                    throw Invalid("'bottomLevelId' and 'topLevelId' are the same level.", "Pass two levels, the top one above the bottom one.");
                }

                RequireProfile(request);
                return null;

            case OpeningKinds.Vertical:
            case OpeningKinds.ByFace:
                if (rectangle || request.BottomLevelId is not null || request.TopLevelId is not null)
                {
                    throw Invalid("'from', 'to', 'bottom', 'top', 'bottomLevelId' and 'topLevelId' do not apply to this kind.", "Pass 'hostId' (a floor, roof or ceiling) and 'profile'.");
                }

                RequireHost(request, "a floor, a roof or a ceiling");
                RequireProfile(request);
                return null;

            default:
                throw Invalid("'kind' must be wall, shaft, vertical or by_face.", "wall: a rectangle in a wall. shaft: between two levels. vertical and by_face: in a floor, roof or ceiling.");
        }
    }

    /// <summary>Checks that a wall opening lies inside the wall.</summary>
    /// <param name="rectangle">The rectangle asked for</param>
    /// <param name="wallLengthMetres">Length of the wall</param>
    /// <param name="wallHeightMetres">Height of the wall</param>
    /// <param name="minMetres">Smallest width or height accepted</param>
    public static void CheckInsideWall(WallOpeningRectangle rectangle, double wallLengthMetres, double wallHeightMetres, double minMetres)
    {
        if (rectangle is null)
        {
            throw new ArgumentNullException(nameof(rectangle));
        }

        if (rectangle.From < 0 || rectangle.To > wallLengthMetres + minMetres)
        {
            throw Invalid("The opening is not along the wall: 'from' and 'to' must be within its length (" + Format(wallLengthMetres) + " m).", "Measure from the start of the wall: 0 <= from < to <= length.");
        }

        if (rectangle.Top > wallHeightMetres + minMetres)
        {
            throw Invalid("The opening is higher than the wall (" + Format(wallHeightMetres) + " m).", "'top' is measured above the base of the wall.");
        }

        if (rectangle.To - rectangle.From < minMetres || rectangle.Top - rectangle.Bottom < minMetres)
        {
            throw Invalid("The opening is too small.", "Make it wider and taller than a few millimetres.");
        }
    }

    private static WallOpeningRectangle Rectangle(CreateOpeningRequest request)
    {
        if (request.From is not { } from || request.To is not { } to || request.Top is not { } top)
        {
            throw Invalid("A wall opening needs 'from', 'to' and 'top'.", "For example from 1, to 2.2, top 2.1 (bottom defaults to 0).");
        }

        double bottom = request.Bottom ?? 0;
        foreach ((string name, double value) in new[] { ("from", from), ("to", to), ("bottom", bottom), ("top", top) })
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || Math.Abs(value) > MaxMetres)
            {
                throw Invalid("'" + name + "' must be a finite length in metres.", "For example 1.5.");
            }
        }

        if (from >= to)
        {
            throw Invalid("'from' must be less than 'to'.", "Both are metres along the wall from its start.");
        }

        if (bottom >= top)
        {
            throw Invalid("'bottom' must be less than 'top'.", "Both are metres above the base of the wall.");
        }

        return new WallOpeningRectangle(from, to, bottom, top);
    }

    private static void RequireHost(CreateOpeningRequest request, string what)
    {
        if (request.HostId is not > 0)
        {
            throw Invalid("'hostId' is required: " + what + ".", "Pass the 64-bit ElementId of the host.");
        }
    }

    private static void RequireProfile(CreateOpeningRequest request)
    {
        if (request.Profile is not { Count: >= 3 } || request.Profile.Count > OpeningLimits.MaxProfilePoints)
        {
            throw Invalid("'profile' needs 3 to 200 points.", "Give the corners in order, for example [[0,0],[1,0],[1,1],[0,1]].");
        }
    }

    private static string Format(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
