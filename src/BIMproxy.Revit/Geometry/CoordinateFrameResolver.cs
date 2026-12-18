// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Revit.Geometry;

/// <summary>
/// Resolved Revit-to-target coordinate frame conversion built exclusively from Revit's <see cref="BasePoint"/> and
/// <see cref="ProjectLocation"/> APIs (never performed by the AI).
/// </summary>
internal sealed class ResolvedCoordinateFrame
{
    /// <summary>Initializes a new instance.</summary>
    public ResolvedCoordinateFrame(
        string frame,
        Transform internalToFrame,
        CoordinateFrameTransform pureTransform,
        UnitsInfo envelopeUnits,
        GeometryUnits geometryUnits)
    {
        Frame = frame;
        InternalToFrame = internalToFrame;
        PureTransform = pureTransform;
        EnvelopeUnits = envelopeUnits;
        GeometryUnits = geometryUnits;
    }

    /// <summary>Gets the canonical frame identifier.</summary>
    public string Frame { get; }

    /// <summary>Gets the Revit rigid transform from internal coordinates (feet) to the target frame (feet).</summary>
    public Transform InternalToFrame { get; }

    /// <summary>Gets the equivalent pure transform in metres.</summary>
    public CoordinateFrameTransform PureTransform { get; }

    /// <summary>Gets the envelope <see cref="UnitsInfo"/> matching <see cref="Frame"/>.</summary>
    public UnitsInfo EnvelopeUnits { get; }

    /// <summary>Gets the explicit length, angle, and angular reference units.</summary>
    public GeometryUnits GeometryUnits { get; }

    /// <summary>Gets this frame of the host for the elements of a link: from the internal coordinates of the link.</summary>
    /// <param name="linkToHost">Transform from the internal coordinates of the link to those of the host (feet)</param>
    public ResolvedCoordinateFrame ForLink(Transform linkToHost)
    {
        Transform composed = InternalToFrame.Multiply(linkToHost);
        var pure = new CoordinateFrameTransform(
            Frame,
            GeometryUnits,
            FeetToMetres(composed.Origin),
            new Point3D(composed.BasisX.X, composed.BasisX.Y, composed.BasisX.Z),
            new Point3D(composed.BasisY.X, composed.BasisY.Y, composed.BasisY.Z),
            new Point3D(composed.BasisZ.X, composed.BasisZ.Y, composed.BasisZ.Z));
        return new ResolvedCoordinateFrame(Frame, composed, pure, EnvelopeUnits, GeometryUnits);
    }

    /// <summary>
    /// Converts a Revit point (already transformed into this frame in internal feet) to a rounded <see cref="Point3D"/> in
    /// metres.
    /// </summary>
    public static Point3D FeetToRoundedMetres(XYZ pointInFrameFeet) =>
        CoordinateFrameTransform.RoundPoint(FeetToMetres(pointInFrameFeet));

    /// <summary>
    /// Converts a Revit point in feet to an unrounded <see cref="Point3D"/> in metres using <see cref="UnitUtils"/>.
    /// </summary>
    public static Point3D FeetToMetres(XYZ pointFeet) => new(
        UnitUtils.ConvertFromInternalUnits(pointFeet.X, UnitTypeId.Meters),
        UnitUtils.ConvertFromInternalUnits(pointFeet.Y, UnitTypeId.Meters),
        UnitUtils.ConvertFromInternalUnits(pointFeet.Z, UnitTypeId.Meters));
}

/// <summary>Resolves <c>project</c>, <c>internal</c>, and <c>shared</c> coordinate frames for a Revit document.</summary>
internal static class CoordinateFrameResolver
{
    /// <summary>Validates and normalizes a raw <c>frame</c> argument.</summary>
    public static string ParseFrame(string? rawFrame)
    {
        if (rawFrame is null)
        {
            return CoordinateFrames.Project;
        }

        string trimmed = rawFrame.Trim();
        if (string.Equals(trimmed, CoordinateFrames.Project, StringComparison.OrdinalIgnoreCase))
        {
            return CoordinateFrames.Project;
        }

        if (string.Equals(trimmed, CoordinateFrames.Internal, StringComparison.OrdinalIgnoreCase))
        {
            return CoordinateFrames.Internal;
        }

        if (string.Equals(trimmed, CoordinateFrames.Shared, StringComparison.OrdinalIgnoreCase))
        {
            return CoordinateFrames.Shared;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Invalid coordinate frame.",
            "Use 'project' (default), 'internal', or 'shared'.",
            ErrorDetails.Technical(("frame", rawFrame)));
    }

    /// <summary>
    /// Resolves the internal-to-target transform for <paramref name="document"/> and canonical <paramref name="frame"/>.
    /// </summary>
    public static ResolvedCoordinateFrame Resolve(Document document, string frame, PrivacyLevel level = PrivacyLevel.Protected)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        switch (frame)
        {
            case CoordinateFrames.Internal:
                return new ResolvedCoordinateFrame(
                    CoordinateFrames.Internal,
                    Transform.Identity,
                    CoordinateFrameTransform.Identity,
                    new UnitsInfo("m", CoordinateFrames.Internal),
                    GeometryUnits.MetresProjectNorth);

            case CoordinateFrames.Project:
                {
                    XYZ projectBaseFeet = BasePoint.GetProjectBasePoint(document).Position;
                    Transform internalToProject = Transform.CreateTranslation(-projectBaseFeet);
                    CoordinateFrameTransform pure = CoordinateFrameTransform.ForProjectBasePoint(
                        ResolvedCoordinateFrame.FeetToMetres(projectBaseFeet));
                    return new ResolvedCoordinateFrame(
                        CoordinateFrames.Project,
                        internalToProject,
                        pure,
                        UnitsInfo.MetresProject,
                        GeometryUnits.MetresProjectNorth);
                }

            case CoordinateFrames.Shared:
                {
                    if (level != PrivacyLevel.Open)
                    {
                        throw new BimproxyException(
                            ErrorCodes.WithheldByPrivacy,
                            "The shared coordinate frame is not available at this privacy level.",
                            "Use the 'internal' or 'project' frame, or ask the user.");
                    }

                    // ProjectLocation.GetTotalTransform() maps shared coordinates to internal coordinates.
                    Transform sharedToInternal = document.ActiveProjectLocation.GetTotalTransform();
                    Transform internalToShared = sharedToInternal.Inverse;
                    CoordinateFrameTransform pure = FromRevitTransform(
                        CoordinateFrames.Shared,
                        GeometryUnits.MetresTrueNorth,
                        internalToShared);
                    return new ResolvedCoordinateFrame(
                        CoordinateFrames.Shared,
                        internalToShared,
                        pure,
                        new UnitsInfo("m", CoordinateFrames.Shared),
                        GeometryUnits.MetresTrueNorth);
                }

            default:
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Invalid coordinate frame.",
                    "Use 'project' (default), 'internal', or 'shared'.",
                    ErrorDetails.Technical(("frame", frame)));
        }
    }

    private static CoordinateFrameTransform FromRevitTransform(string frame, GeometryUnits units, Transform transform) =>
        new(
            frame,
            units,
            ResolvedCoordinateFrame.FeetToMetres(transform.Origin),
            new Point3D(transform.BasisX.X, transform.BasisX.Y, transform.BasisX.Z),
            new Point3D(transform.BasisY.X, transform.BasisY.Y, transform.BasisY.Z),
            new Point3D(transform.BasisZ.X, transform.BasisZ.Y, transform.BasisZ.Z));
}
