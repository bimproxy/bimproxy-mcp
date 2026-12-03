// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Units;

namespace BIMproxy.Core.Geometry;

/// <summary>Result of projecting a 2D placement point onto a straight host wall segment in project metres.</summary>
/// <param name="DistanceAlongWallMetres">Distance along the wall from its start point, in metres.</param>
/// <param name="ProjectedX">Projected X coordinate on the wall centerline, in metres.</param>
/// <param name="ProjectedY">Projected Y coordinate on the wall centerline, in metres.</param>
/// <param name="PerpendicularDistanceMetres">Unsigned perpendicular distance from the input point to the wall curve, in metres.</param>
public sealed record HostedWallProjection(
    double DistanceAlongWallMetres,
    double ProjectedX,
    double ProjectedY,
    double PerpendicularDistanceMetres);

/// <summary>
/// Pure geometry and fit-validation helpers for <c>place_hosted_instance</c> (no Revit dependency).
/// </summary>
public static class HostedPlacementCalculator
{
    /// <summary>Geometric tolerance (0.1 mm) used when comparing opening fit against wall bounds.</summary>
    public const double FitToleranceMetres = 1e-4;

    /// <summary>Minimum allowed perpendicular tolerance (metres) when projecting an input <c>point</c> onto a host wall.</summary>
    public const double MinPointProjectionToleranceMetres = 0.5;

    /// <summary>Extra margin added to host wall width when validating a <c>point</c> projection onto a thick wall (metres).</summary>
    public const double WallWidthProjectionMarginMetres = 0.25;

    /// <summary>Computes the maximum perpendicular distance allowed when projecting <c>point</c> onto a wall of width <paramref name="wallWidthMetres"/>.</summary>
    /// <param name="wallWidthMetres">Host wall thickness in metres.</param>
    /// <returns>Allowed perpendicular distance in metres.</returns>
    public static double ComputeMaxPointProjectionDistance(double wallWidthMetres)
    {
        double safeWidth = CoordinateFrameTransform.IsFinite(wallWidthMetres) && wallWidthMetres > 0.0
            ? wallWidthMetres
            : 0.0;
        return Math.Max(MinPointProjectionToleranceMetres, safeWidth + WallWidthProjectionMarginMetres);
    }

    /// <summary>Validates a 2D project-frame point <c>[x, y]</c> in metres.</summary>
    /// <param name="point">Raw input coordinates.</param>
    /// <returns>The validated <c>(X, Y)</c> pair in metres.</returns>
    public static (double X, double Y) ValidatePoint2D(IReadOnlyList<double>? point)
    {
        if (point is null || point.Count != 2)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'point' must be a 2-element [x, y] array in metres.",
                "Pass [x, y] in metres in the project coordinate frame, or use 'distanceAlongWall'.");
        }

        double x = point[0];
        double y = point[1];
        if (!CoordinateFrameTransform.IsFinite(x) || !CoordinateFrameTransform.IsFinite(y))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'point' contains a non-finite coordinate.",
                "Pass finite numeric coordinates [x, y] in metres.");
        }

        if (Math.Abs(x) > WallPathBuilder.MaxMagnitudeMetres || Math.Abs(y) > WallPathBuilder.MaxMagnitudeMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'point' exceeds the supported coordinate range (+/- {0} m).",
                    WallPathBuilder.MaxMagnitudeMetres),
                "Use coordinates in metres relative to the Project Base Point.");
        }

        return (x, y);
    }

    /// <summary>Validates <paramref name="distanceMetres"/> along a host wall of length <paramref name="wallLengthMetres"/> and checks horizontal opening fit.</summary>
    /// <param name="distanceMetres">Requested distance from wall start in metres.</param>
    /// <param name="wallLengthMetres">Host wall length in metres.</param>
    /// <param name="typeWidthMetres">Opening width from the family type in metres, or null when unavailable.</param>
    /// <returns>The validated distance in metres.</returns>
    public static double ValidateDistanceAlongWall(double distanceMetres, double wallLengthMetres, double? typeWidthMetres)
    {
        if (!CoordinateFrameTransform.IsFinite(distanceMetres))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'distanceAlongWall' must be a finite number in metres.",
                "Pass a distance in metres between 0 and the host wall length.");
        }

        ValidateWallLength(wallLengthMetres);
        ValidateOpeningFit(distanceMetres, wallLengthMetres, typeWidthMetres);
        return distanceMetres;
    }

    /// <summary>
    /// Projects a 2D point <c>(pointX, pointY)</c> onto a straight host wall segment <c>(start -> end)</c> in project metres,
    /// verifies perpendicular proximity, and checks horizontal opening fit.
    /// </summary>
    /// <param name="pointX">Input X coordinate in project metres.</param>
    /// <param name="pointY">Input Y coordinate in project metres.</param>
    /// <param name="startX">Wall start X coordinate in project metres.</param>
    /// <param name="startY">Wall start Y coordinate in project metres.</param>
    /// <param name="endX">Wall end X coordinate in project metres.</param>
    /// <param name="endY">Wall end Y coordinate in project metres.</param>
    /// <param name="maxPerpendicularDistanceMetres">Maximum allowed perpendicular distance from the wall curve in metres.</param>
    /// <param name="typeWidthMetres">Opening width from the family type in metres, or null when unavailable.</param>
    /// <returns>The validated projection along the wall.</returns>
    public static HostedWallProjection ProjectPointOntoLine2D(
        double pointX,
        double pointY,
        double startX,
        double startY,
        double endX,
        double endY,
        double maxPerpendicularDistanceMetres,
        double? typeWidthMetres)
    {
        double dx = endX - startX;
        double dy = endY - startY;
        double wallLength = Math.Sqrt((dx * dx) + (dy * dy));
        ValidateWallLength(wallLength);

        double ux = dx / wallLength;
        double uy = dy / wallLength;
        double px = pointX - startX;
        double py = pointY - startY;

        double along = (px * ux) + (py * uy);
        double perpendicular = Math.Abs((px * uy) - (py * ux));

        if (perpendicular > maxPerpendicularDistanceMetres + FitToleranceMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The requested 'point' is too far from the host wall (perpendicular distance {0:0.###} m; maximum {1:0.###} m).",
                    Quantities.RoundLength(perpendicular),
                    Quantities.RoundLength(maxPerpendicularDistanceMetres)),
                "Pass a [x, y] point on or near the host wall in project coordinates, or use 'distanceAlongWall'.",
                ErrorDetails.Technical(
                    ("perpendicularDistanceMetres", Quantities.RoundLength(perpendicular).ToString(CultureInfo.InvariantCulture)),
                    ("maxPerpendicularDistanceMetres", Quantities.RoundLength(maxPerpendicularDistanceMetres).ToString(CultureInfo.InvariantCulture)),
                    ("wallLengthMetres", Quantities.RoundLength(wallLength).ToString(CultureInfo.InvariantCulture))));
        }

        ValidateOpeningFit(along, wallLength, typeWidthMetres);

        double clampedAlong = Math.Max(0.0, Math.Min(wallLength, along));
        return new HostedWallProjection(
            DistanceAlongWallMetres: clampedAlong,
            ProjectedX: startX + (clampedAlong * ux),
            ProjectedY: startY + (clampedAlong * uy),
            PerpendicularDistanceMetres: perpendicular);
    }

    /// <summary>
    /// Verifies that an opening centered at <paramref name="distanceAlongWallMetres"/> with optional width
    /// <paramref name="typeWidthMetres"/> fits completely inside a host wall of length <paramref name="wallLengthMetres"/>.
    /// Always includes both wall length and type width (when known) in the error message.
    /// </summary>
    /// <param name="distanceAlongWallMetres">Center distance along the wall from its start point, in metres.</param>
    /// <param name="wallLengthMetres">Host wall length in metres.</param>
    /// <param name="typeWidthMetres">Opening width from the family type in metres, or null when unavailable.</param>
    public static void ValidateOpeningFit(double distanceAlongWallMetres, double wallLengthMetres, double? typeWidthMetres)
    {
        ValidateWallLength(wallLengthMetres);

        double roundedWallLength = Quantities.RoundLength(wallLengthMetres);
        double roundedDistance = Quantities.RoundLength(distanceAlongWallMetres);

        if (typeWidthMetres is { } width && CoordinateFrameTransform.IsFinite(width) && width > 0.0)
        {
            double roundedWidth = Quantities.RoundLength(width);

            if (width >= wallLengthMetres - FitToleranceMetres)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The opening does not fit in the host wall: type width is {0:0.###} m and wall length is {1:0.###} m.",
                        roundedWidth,
                        roundedWallLength),
                    "Choose a narrower door/window type or a longer host wall.",
                    ErrorDetails.Technical(
                        ("wallLengthMetres", roundedWallLength.ToString(CultureInfo.InvariantCulture)),
                        ("typeWidthMetres", roundedWidth.ToString(CultureInfo.InvariantCulture)),
                        ("distanceAlongWallMetres", roundedDistance.ToString(CultureInfo.InvariantCulture))));
            }

            double halfWidth = width / 2.0;
            if (distanceAlongWallMetres < halfWidth - FitToleranceMetres
                || distanceAlongWallMetres > wallLengthMetres - halfWidth + FitToleranceMetres)
            {
                double minCenter = Quantities.RoundLength(halfWidth);
                double maxCenter = Quantities.RoundLength(wallLengthMetres - halfWidth);
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The opening does not fit in the host wall at {0:0.###} m: type width is {1:0.###} m and wall length is {2:0.###} m (valid center distance: {3:0.###} m to {4:0.###} m).",
                        roundedDistance,
                        roundedWidth,
                        roundedWallLength,
                        minCenter,
                        maxCenter),
                    "Adjust 'distanceAlongWall' or 'point' so the opening fits inside the host wall length, or choose a narrower type.",
                    ErrorDetails.Technical(
                        ("wallLengthMetres", roundedWallLength.ToString(CultureInfo.InvariantCulture)),
                        ("typeWidthMetres", roundedWidth.ToString(CultureInfo.InvariantCulture)),
                        ("distanceAlongWallMetres", roundedDistance.ToString(CultureInfo.InvariantCulture)),
                        ("minDistanceMetres", minCenter.ToString(CultureInfo.InvariantCulture)),
                        ("maxDistanceMetres", maxCenter.ToString(CultureInfo.InvariantCulture))));
            }

            return;
        }

        if (distanceAlongWallMetres < -FitToleranceMetres || distanceAlongWallMetres > wallLengthMetres + FitToleranceMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The placement position ({0:0.###} m) lies outside the host wall (wall length is {1:0.###} m).",
                    roundedDistance,
                    roundedWallLength),
                "Pass 'distanceAlongWall' between 0 and the host wall length, or a 'point' along the wall.",
                ErrorDetails.Technical(
                    ("wallLengthMetres", roundedWallLength.ToString(CultureInfo.InvariantCulture)),
                    ("distanceAlongWallMetres", roundedDistance.ToString(CultureInfo.InvariantCulture))));
        }
    }

    /// <summary>Validates an explicit <c>sillHeight</c> in metres against the host wall vertical span and optional opening height.</summary>
    /// <param name="sillHeightMetres">Requested sill height above the host wall's base level, in metres.</param>
    /// <param name="wallBaseOffsetMetres">Host wall base offset relative to its base level, in metres.</param>
    /// <param name="wallHeightMetres">Host wall height in metres.</param>
    /// <param name="typeHeightMetres">Opening height from the family type in metres, or null when unavailable.</param>
    /// <param name="wallLengthMetres">Host wall length in metres (included in fit error details).</param>
    /// <param name="typeWidthMetres">Opening width from the family type in metres, or null when unavailable.</param>
    /// <returns>The validated sill height in metres.</returns>
    public static double ValidateSillHeight(
        double sillHeightMetres,
        double wallBaseOffsetMetres,
        double wallHeightMetres,
        double? typeHeightMetres,
        double wallLengthMetres,
        double? typeWidthMetres)
    {
        if (!CoordinateFrameTransform.IsFinite(sillHeightMetres))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'sillHeight' must be a finite number in metres.",
                "Pass a numeric sill height in metres (for example 1.0), or omit it to use the type default.");
        }

        if (Math.Abs(sillHeightMetres) > WallPathBuilder.MaxMagnitudeMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'sillHeight' exceeds the supported range (+/- {0} m).",
                    WallPathBuilder.MaxMagnitudeMetres),
                "Pass a sill height in metres within the host wall height.");
        }

        if (wallHeightMetres > 0.0)
        {
            double wallBottom = wallBaseOffsetMetres;
            double wallTop = wallBaseOffsetMetres + wallHeightMetres;
            double roundedSill = Quantities.RoundLength(sillHeightMetres);
            double roundedWallBottom = Quantities.RoundLength(wallBottom);
            double roundedWallTop = Quantities.RoundLength(wallTop);
            double roundedWallLength = Quantities.RoundLength(wallLengthMetres);

            if (sillHeightMetres < wallBottom - FitToleranceMetres || sillHeightMetres >= wallTop - FitToleranceMetres)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    FormatVerticalFitMessage(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "The opening does not fit vertically in the host wall: sillHeight ({0:0.###} m) is outside the wall vertical span ({1:0.###} m to {2:0.###} m)",
                            roundedSill,
                            roundedWallBottom,
                            roundedWallTop),
                        roundedWallLength,
                        typeWidthMetres),
                    "Adjust 'sillHeight' so the opening sits within the host wall height.",
                    BuildFitDetails(roundedWallLength, typeWidthMetres, ("sillHeightMetres", roundedSill), ("wallHeightMetres", Quantities.RoundLength(wallHeightMetres))));
            }

            if (typeHeightMetres is { } height && CoordinateFrameTransform.IsFinite(height) && height > 0.0
                && sillHeightMetres + height > wallTop + FitToleranceMetres)
            {
                double roundedTypeHeight = Quantities.RoundLength(height);
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    FormatVerticalFitMessage(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "The opening does not fit vertically in the host wall: sillHeight ({0:0.###} m) + type height ({1:0.###} m) exceeds wall top ({2:0.###} m)",
                            roundedSill,
                            roundedTypeHeight,
                            roundedWallTop),
                        roundedWallLength,
                        typeWidthMetres),
                    "Lower 'sillHeight', choose a shorter opening type, or increase the host wall height.",
                    BuildFitDetails(roundedWallLength, typeWidthMetres, ("sillHeightMetres", roundedSill), ("typeHeightMetres", roundedTypeHeight), ("wallHeightMetres", Quantities.RoundLength(wallHeightMetres))));
            }
        }

        return sillHeightMetres;
    }

    /// <summary>Verifies that an opening with default sill height is not taller than the host wall itself.</summary>
    /// <param name="wallHeightMetres">Host wall height in metres.</param>
    /// <param name="typeHeightMetres">Opening height from the family type in metres, or null when unavailable.</param>
    /// <param name="wallLengthMetres">Host wall length in metres.</param>
    /// <param name="typeWidthMetres">Opening width from the family type in metres, or null when unavailable.</param>
    public static void ValidateVerticalFitForDefaultSill(
        double wallHeightMetres,
        double? typeHeightMetres,
        double wallLengthMetres,
        double? typeWidthMetres)
    {
        if (wallHeightMetres > 0.0
            && typeHeightMetres is { } height
            && CoordinateFrameTransform.IsFinite(height)
            && height > wallHeightMetres + FitToleranceMetres)
        {
            double roundedWallHeight = Quantities.RoundLength(wallHeightMetres);
            double roundedTypeHeight = Quantities.RoundLength(height);
            double roundedWallLength = Quantities.RoundLength(wallLengthMetres);
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                FormatVerticalFitMessage(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The opening does not fit vertically in the host wall: type height ({0:0.###} m) exceeds wall height ({1:0.###} m)",
                        roundedTypeHeight,
                        roundedWallHeight),
                    roundedWallLength,
                    typeWidthMetres),
                "Choose a shorter opening type or increase the host wall height.",
                BuildFitDetails(roundedWallLength, typeWidthMetres, ("typeHeightMetres", roundedTypeHeight), ("wallHeightMetres", roundedWallHeight)));
        }
    }

    private static void ValidateWallLength(double wallLengthMetres)
    {
        if (!CoordinateFrameTransform.IsFinite(wallLengthMetres) || wallLengthMetres <= FitToleranceMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The host wall has no usable length.",
                "Choose a valid wall with a non-zero location curve.");
        }
    }

    private static string FormatVerticalFitMessage(string prefix, double roundedWallLength, double? typeWidthMetres)
    {
        if (typeWidthMetres is { } width && CoordinateFrameTransform.IsFinite(width) && width > 0.0)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} (wall length is {1:0.###} m, type width is {2:0.###} m).",
                prefix,
                roundedWallLength,
                Quantities.RoundLength(width));
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} (wall length is {1:0.###} m).",
            prefix,
            roundedWallLength);
    }

    private static IReadOnlyDictionary<string, Contracts.Model.ModelText> BuildFitDetails(
        double roundedWallLength,
        double? typeWidthMetres,
        params (string Key, double Value)[] extras)
    {
        var pairs = new List<(string Key, string Value)>(extras.Length + 2)
        {
            ("wallLengthMetres", roundedWallLength.ToString(CultureInfo.InvariantCulture)),
        };

        if (typeWidthMetres is { } width && CoordinateFrameTransform.IsFinite(width) && width > 0.0)
        {
            pairs.Add(("typeWidthMetres", Quantities.RoundLength(width).ToString(CultureInfo.InvariantCulture)));
        }

        foreach ((string key, double value) in extras)
        {
            pairs.Add((key, value.ToString(CultureInfo.InvariantCulture)));
        }

        return ErrorDetails.Technical(pairs.ToArray());
    }
}
