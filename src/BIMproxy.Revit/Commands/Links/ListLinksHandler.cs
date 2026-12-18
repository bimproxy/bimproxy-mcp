// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Links;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Links;

/// <summary>
/// Handler for <c>list_links</c>: lists Revit links (<see cref="RevitLinkInstance"/>) and CAD links/imports
/// (<see cref="ImportInstance"/>), ordered by kind, link name (ordinal), then instance id, without ever exposing file paths.
/// </summary>
public sealed class ListLinksHandler : RevitToolHandler<ListLinksRequest, Page<LinkInfo>>
{
    private const int DirectionDecimals = 9;
    private static readonly char[] PathSeparators = ['\\', '/'];

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ListLinksHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator;
        _text = text;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ListLinksTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListLinksRequest> RequestTypeInfo => ContractsJsonContext.Default.ListLinksRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<LinkInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageLinkInfo;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<LinkInfo> Execute(ToolCall<ListLinksRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        string? requestedKind = ParseKind(toolCall.Request.Kind);
        Document doc = toolCall.Document.Document;

        var rows = new List<LinkRow>();

        if (requestedKind is null || string.Equals(requestedKind, LinkKinds.Revit, StringComparison.Ordinal))
        {
            foreach ((RevitLinkInstance revitLink, RevitLinkType? linkType, LinkedFileStatus status) in LinkReader.ReadRevitLinks(doc))
            {
                string rawName = StripDirectoryPath(GetRevitLinkName(revitLink, linkType));
                rows.Add(new LinkRow(LinkKinds.Revit, rawName, RevitElements.ToInt64(revitLink.Id), revitLink, linkType, status, null, null));
            }
        }

        if (requestedKind is null || string.Equals(requestedKind, LinkKinds.Cad, StringComparison.Ordinal))
        {
            foreach (ImportInstance cadLink in LinkReader.ReadCadLinks(doc))
            {
                string rawName = StripDirectoryPath(GetCadLinkName(doc, cadLink));
                rows.Add(new LinkRow(LinkKinds.Cad, rawName, RevitElements.ToInt64(cadLink.Id), null, null, LinkedFileStatus.Invalid, cadLink, null));
            }
        }

        if (requestedKind is null || string.Equals(requestedKind, LinkKinds.Image, StringComparison.Ordinal))
        {
            foreach (Element image in LinkReader.ReadInstances(doc, typeof(ImageInstance)))
            {
                rows.Add(new LinkRow(LinkKinds.Image, StripDirectoryPath(TypeName(doc, image)), RevitElements.ToInt64(image.Id), null, null, LinkedFileStatus.Invalid, null, image));
            }
        }

        if (requestedKind is null || string.Equals(requestedKind, LinkKinds.PointCloud, StringComparison.Ordinal))
        {
            foreach (Element cloud in LinkReader.ReadInstances(doc, typeof(PointCloudInstance)))
            {
                rows.Add(new LinkRow(LinkKinds.PointCloud, StripDirectoryPath(TypeName(doc, cloud)), RevitElements.ToInt64(cloud.Id), null, null, LinkedFileStatus.Invalid, null, cloud));
            }
        }

        rows.Sort(static (a, b) =>
        {
            int byKind = string.CompareOrdinal(a.Kind, b.Kind);
            if (byKind != 0)
            {
                return byKind;
            }

            int byName = string.CompareOrdinal(a.RawName, b.RawName);
            return byName != 0 ? byName : a.InstanceId.CompareTo(b.InstanceId);
        });

        XYZ? projectBasePosition = null;

        return Paginator.Paginate(rows, window, row =>
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            if (row.RevitLink is { } revitLink)
            {
                projectBasePosition ??= BasePoint.GetProjectBasePoint(doc).Position;
                return ProjectRevitLink(revitLink, row.RevitLinkType, row.Status, row.RawName, projectBasePosition);
            }

            return row.Other is { } other ? ProjectOther(doc, row.Kind, other, row.RawName) : ProjectCadLink(doc, row.CadLink!, row.RawName);
        });
    }

    private LinkInfo ProjectOther(Document doc, string kind, Element instance, string rawName)
    {
        ElementId typeId = instance.GetTypeId();
        ElementId owner = instance.OwnerViewId;
        return new LinkInfo(
            Kind: kind,
            Instance: RevitElements.ToRef(instance),
            Name: _text.Create(rawName, DataClass.FilePath, Aliases.File),
            Type: typeId != ElementId.InvalidElementId && doc.GetElement(typeId) is { } type ? RevitElements.ToRef(type) : null,
            OwnerView: owner != ElementId.InvalidElementId && doc.GetElement(owner) is { } view ? RevitElements.ToRef(view) : null);
    }

    private static string TypeName(Document doc, Element instance) =>
        doc.GetElement(instance.GetTypeId())?.Name ?? instance.Name ?? string.Empty;

    private LinkInfo ProjectRevitLink(RevitLinkInstance instance, RevitLinkType? linkType, LinkedFileStatus status, string rawName, XYZ projectBasePosition)
    {
        ElementRef typeRef = linkType is not null
            ? RevitElements.ToRef(linkType)
            : new ElementRef(RevitElements.ToInt64(instance.GetTypeId()), string.Empty);

        string loadState = LinkReader.FormatLoadState(status);

        bool isNested = linkType?.IsNestedLink ?? false;
        Transform totalTransform = instance.GetTotalTransform();
        XYZ relativeOrigin = totalTransform.Origin - projectBasePosition;

        var transform = new LinkTransform(
            Origin:
            [
                Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(relativeOrigin.X, UnitTypeId.Meters)),
                Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(relativeOrigin.Y, UnitTypeId.Meters)),
                Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(relativeOrigin.Z, UnitTypeId.Meters)),
            ],
            BasisX: RoundVector(totalTransform.BasisX),
            BasisY: RoundVector(totalTransform.BasisY),
            BasisZ: RoundVector(totalTransform.BasisZ));

        return new LinkInfo(
            Kind: LinkKinds.Revit,
            Instance: RevitElements.ToRef(instance),
            Name: _text.Create(rawName, DataClass.FilePath, Aliases.File),
            Type: typeRef,
            LoadState: loadState,
            IsNested: isNested,
            Transform: transform,
            SharedPositioning: GetSharedPositioning(instance));
    }

    private LinkInfo ProjectCadLink(Document doc, ImportInstance instance, string rawName)
    {
        ElementRef? ownerView = null;
        if (instance.OwnerViewId != ElementId.InvalidElementId && doc.GetElement(instance.OwnerViewId) is Element viewElement)
        {
            ownerView = RevitElements.ToRef(viewElement);
        }

        return new LinkInfo(
            Kind: LinkKinds.Cad,
            Instance: RevitElements.ToRef(instance),
            Name: _text.Create(rawName, DataClass.FilePath, Aliases.File),
            IsLinked: instance.IsLinked,
            ViewSpecific: instance.ViewSpecific,
            OwnerView: ownerView);
    }

    private static string? ParseKind(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, LinkKinds.Revit, StringComparison.OrdinalIgnoreCase))
        {
            return LinkKinds.Revit;
        }

        if (string.Equals(trimmed, LinkKinds.Cad, StringComparison.OrdinalIgnoreCase))
        {
            return LinkKinds.Cad;
        }

        if (string.Equals(trimmed, LinkKinds.Image, StringComparison.OrdinalIgnoreCase))
        {
            return LinkKinds.Image;
        }

        if (string.Equals(trimmed, LinkKinds.PointCloud, StringComparison.OrdinalIgnoreCase))
        {
            return LinkKinds.PointCloud;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Invalid link kind filter.",
            "Use 'revit', 'cad', 'image' or 'pointCloud', or omit 'kind' to return all.",
            ErrorDetails.Technical(("kind", raw)));
    }

    private static string GetRevitLinkName(RevitLinkInstance instance, RevitLinkType? linkType)
    {
        if (linkType is not null && !string.IsNullOrEmpty(linkType.Name))
        {
            return linkType.Name;
        }

        return instance.Name ?? string.Empty;
    }

    private static string GetCadLinkName(Document doc, ImportInstance instance)
    {
        ElementId typeId = instance.GetTypeId();
        if (typeId != ElementId.InvalidElementId && doc.GetElement(typeId) is CADLinkType cadType && !string.IsNullOrEmpty(cadType.Name))
        {
            return cadType.Name;
        }

        if (!string.IsNullOrEmpty(instance.Name))
        {
            return instance.Name;
        }

        if (instance.Category is { } category && !string.IsNullOrEmpty(category.Name))
        {
            return category.Name;
        }

        return string.Empty;
    }

    private static string StripDirectoryPath(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        int lastSeparator = raw.LastIndexOfAny(PathSeparators);
        if (lastSeparator < 0 || lastSeparator == raw.Length - 1)
        {
            return raw;
        }

        return raw.Substring(lastSeparator + 1);
    }

    private static bool? GetSharedPositioning(RevitLinkInstance instance)
    {
        Parameter? parameter = instance.get_Parameter(BuiltInParameter.GEO_LOCATION);
        if (parameter is null)
        {
            return null;
        }

        return parameter.StorageType switch
        {
            StorageType.ElementId => parameter.AsElementId() != ElementId.InvalidElementId,
            StorageType.Integer => parameter.AsInteger() != 0,
            _ => null,
        };
    }

    private static double[] RoundVector(XYZ vector) =>
    [
        RoundDirection(vector.X),
        RoundDirection(vector.Y),
        RoundDirection(vector.Z),
    ];

    private static double RoundDirection(double value)
    {
        double rounded = Math.Round(value, DirectionDecimals, MidpointRounding.AwayFromZero);
        return rounded == 0 ? 0 : rounded;
    }

    private sealed record LinkRow(
        string Kind,
        string RawName,
        long InstanceId,
        RevitLinkInstance? RevitLink,
        RevitLinkType? RevitLinkType,
        LinkedFileStatus Status,
        ImportInstance? CadLink,
        Element? Other);
}
