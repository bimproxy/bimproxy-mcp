// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Links;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// A loaded, top-level Revit link of the host document, read through one of its instances: the linked document and the
/// transform from its internal coordinates to the host's. Read-only: nothing is ever written to <see cref="Document"/>.
/// </summary>
public sealed class LinkedModel
{
    private LinkedModel(Document host, RevitLinkInstance instance, Document document, Transform toHost)
    {
        Host = host;
        Instance = instance;
        Document = document;
        ToHost = toHost;
        InstanceId = RevitElements.ToInt64(instance.Id);
    }

    /// <summary>Gets the host document.</summary>
    public Document Host { get; }

    /// <summary>Gets the link instance in the host document.</summary>
    public RevitLinkInstance Instance { get; }

    /// <summary>Gets the 64-bit id of the link instance.</summary>
    public long InstanceId { get; }

    /// <summary>Gets the linked document.</summary>
    public Document Document { get; }

    /// <summary>Gets the transform from the internal coordinates of the link to the internal coordinates of the host (feet).</summary>
    public Transform ToHost { get; }

    /// <summary>Resolves the optional <c>linkInstanceId</c> of a request; null when it is absent.</summary>
    public static LinkedModel? ResolveOptional(Document host, long? linkInstanceId) =>
        linkInstanceId is { } id ? Resolve(host, id) : null;

    /// <summary>Resolves a Revit link instance of <paramref name="host"/>, or throws an error that says what to do.</summary>
    public static LinkedModel Resolve(Document host, long linkInstanceId)
    {
        var details = ErrorDetails.Technical(
            (LinkedElements.ArgumentName, linkInstanceId.ToString(CultureInfo.InvariantCulture)));
        if (linkInstanceId <= 0 || host.GetElement(new ElementId(linkInstanceId)) is not RevitLinkInstance instance)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'linkInstanceId' is not a Revit link instance of this document.",
                "Use the instance id of a Revit link from list_links (kind 'revit').",
                details);
        }

        if (host.GetElement(instance.GetTypeId()) is RevitLinkType { IsNestedLink: true })
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This Revit link is nested in another link: its elements are read through the link that contains it.",
                "Use the instance id of a top-level link from list_links (isNested false).",
                details);
        }

        Document? linked = instance.GetLinkDocument();
        if (linked is null)
        {
            throw new BimproxyException(
                ErrorCodes.DocumentNotFound,
                "This Revit link is not loaded: its elements cannot be read.",
                "Ask the user to reload the link (manage_links 'reload'), then retry.",
                details);
        }

        Transform? toHost = ReadTransform(instance);
        if (toHost is null || !toHost.IsConformal)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The placement of this Revit link cannot be read, so its elements cannot be given in host coordinates.",
                "Ask the user to check the link in Revit (Manage Links), then retry.",
                details);
        }

        return new LinkedModel(host, instance, linked, toHost);
    }

    /// <summary>Gets the rotation of the link around the host Z axis, in radians.</summary>
    public double RotationAroundZ() => System.Math.Atan2(ToHost.BasisX.Y, ToHost.BasisX.X);

    private static Transform? ReadTransform(RevitLinkInstance instance)
    {
        try
        {
            return instance.GetTotalTransform();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // An instance whose placement Revit cannot compute is reported to the caller as unreadable.
            return null;
        }
    }
}
