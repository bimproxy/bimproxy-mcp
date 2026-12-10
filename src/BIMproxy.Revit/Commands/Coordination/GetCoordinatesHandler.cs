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
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Coordination;

/// <summary>Shared readers of the coordination tools: base points, true north, project locations.</summary>
internal static class CoordinationSupport
{
    /// <summary>Gets the project base point, or throws when the document has none.</summary>
    /// <param name="document">The project document.</param>
    /// <returns>The base point.</returns>
    public static BasePoint ProjectBasePoint(Document document) =>
        BasePoint.GetProjectBasePoint(document) ?? throw NoPoint("project base point");

    /// <summary>Gets the survey point, or throws when the document has none.</summary>
    /// <param name="document">The project document.</param>
    /// <returns>The survey point.</returns>
    public static BasePoint SurveyPoint(Document document) =>
        BasePoint.GetSurveyPoint(document) ?? throw NoPoint("survey point");

    /// <summary>Converts a length from internal feet to rounded metres.</summary>
    /// <param name="feet">Length in feet.</param>
    /// <returns>Metres.</returns>
    public static double Metres(double feet) => RevitUnits.ToRoundedMetres(feet);

    /// <summary>Converts metres to internal feet.</summary>
    /// <param name="metres">Length in metres.</param>
    /// <returns>Feet.</returns>
    public static double Feet(double metres) => RevitUnits.ToFeet(metres);

    /// <summary>Tells whether real-world coordinates are withheld at a privacy level (everything but Open).</summary>
    /// <param name="level">The privacy level of the call.</param>
    /// <returns>True at the Protected and Strict levels.</returns>
    public static bool Withholds(PrivacyLevel level) => level != PrivacyLevel.Open;

    /// <summary>Adds the warning that real-world coordinates were withheld (one per response).</summary>
    /// <param name="warn">The warning sink of the call.</param>
    public static void WarnWithheld(Action<string, string> warn) =>
        warn(CoordinationTools.WithheldWarningCode, CoordinationTools.WithheldWarningMessage);

    /// <summary>Reads a base point.</summary>
    /// <param name="point">The project base point or the survey point.</param>
    /// <param name="withhold">True to leave out the shared coordinates, and the internal position of a survey point.</param>
    /// <returns>Its position, shared coordinates and state.</returns>
    public static CoordinatePoint ReadPoint(BasePoint point, bool withhold = false)
    {
        // BasePoint.Position, SharedPosition (2019.2), Clipped (2021.1) and Element.Pinned exist in every supported version.
        if (withhold)
        {
            // The internal position of the survey point is the offset of the site when it sits on the shared origin.
            XYZ own = point.Position;
            return new CoordinatePoint(
                point.IsShared ? null : [Metres(own.X), Metres(own.Y), Metres(own.Z)],
                null,
                null,
                null,
                point.Clipped,
                point.Pinned,
                RevitElements.ToRef(point));
        }

        XYZ position = point.Position;
        XYZ shared = point.SharedPosition;
        return new CoordinatePoint(
            [Metres(position.X), Metres(position.Y), Metres(position.Z)],
            Metres(shared.X),
            Metres(shared.Y),
            Metres(shared.Z),
            point.Clipped,
            point.Pinned,
            RevitElements.ToRef(point));
    }

    /// <summary>Reads the angle of project north to true north of the active project location, in degrees.</summary>
    /// <param name="document">The project document.</param>
    /// <returns>The angle.</returns>
    public static double AngleToTrueNorth(Document document)
    {
        using ProjectPosition position = document.ActiveProjectLocation.GetProjectPosition(XYZ.Zero);
        return Quantities.RoundNumber(UnitUtils.ConvertFromInternalUnits(position.Angle, UnitTypeId.Degrees));
    }

    private static BimproxyException NoPoint(string name) =>
        new(ErrorCodes.WrongDocumentKind, "This document has no " + name + ".", "Switch to a project document.");
}

/// <summary>
/// Handler for <c>get_coordinates</c> (coordination, Read): base point, survey point, true north, project locations, site,
/// and the Revit links that can share their coordinates.
/// </summary>
public sealed class GetCoordinatesHandler : RevitToolHandler<GetCoordinatesRequest, GetCoordinatesResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public GetCoordinatesHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CoordinationTools.GetCoordinates;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetCoordinatesRequest> RequestTypeInfo => ContractsJsonContext.Default.GetCoordinatesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetCoordinatesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetCoordinatesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override GetCoordinatesResult Execute(ToolCall<GetCoordinatesRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        bool withhold = CoordinationSupport.Withholds(toolCall.Egress.Level);
        ProjectLocation active = document.ActiveProjectLocation;
        var locations = new List<ProjectLocationInfo>();
        foreach (ProjectLocation location in document.ProjectLocations)
        {
            locations.Add(ReadLocation(location, location.Id == active.Id, withhold));
        }

        locations.Sort(static (a, b) => a.Element.Id.CompareTo(b.Element.Id));
        ProjectLocationInfo activeInfo = locations.Find(l => l.IsActive) ?? ReadLocation(active, true, withhold);

        var links = new List<CoordinateLinkInfo>();
        foreach ((RevitLinkInstance instance, RevitLinkType? type, LinkedFileStatus _) in LinkReader.ReadRevitLinks(document))
        {
            string name = type is not null && !string.IsNullOrEmpty(type.Name) ? type.Name : instance.Name ?? string.Empty;
            links.Add(new CoordinateLinkInfo(
                RevitElements.ToRef(instance),
                _text.Create(name, DataClass.FilePath, Aliases.File),
                SharedPositioning(instance)));
        }

        links.Sort(static (a, b) => a.Instance.Id.CompareTo(b.Instance.Id));

        if (withhold)
        {
            CoordinationSupport.WarnWithheld(toolCall.Warn);
        }

        return new GetCoordinatesResult(
            CoordinationSupport.ReadPoint(CoordinationSupport.ProjectBasePoint(document), withhold),
            CoordinationSupport.ReadPoint(CoordinationSupport.SurveyPoint(document), withhold),
            CoordinationSupport.AngleToTrueNorth(document),
            activeInfo,
            locations,
            ReadSite(document.SiteLocation),
            links);
    }

    private static bool? SharedPositioning(RevitLinkInstance instance)
    {
        Parameter? parameter = instance.get_Parameter(BuiltInParameter.GEO_LOCATION);
        return parameter?.StorageType switch
        {
            StorageType.ElementId => parameter.AsElementId() != ElementId.InvalidElementId,
            StorageType.Integer => parameter.AsInteger() != 0,
            _ => null,
        };
    }

    private ProjectLocationInfo ReadLocation(ProjectLocation location, bool isActive, bool withhold)
    {
        using ProjectPosition position = location.GetProjectPosition(XYZ.Zero);
        return new ProjectLocationInfo(
            RevitElements.ToRef(location),
            _text.Create(location.Name, DataClass.Technical),
            isActive,
            withhold ? null : CoordinationSupport.Metres(position.EastWest),
            withhold ? null : CoordinationSupport.Metres(position.NorthSouth),
            withhold ? null : CoordinationSupport.Metres(position.Elevation),
            Quantities.RoundNumber(UnitUtils.ConvertFromInternalUnits(position.Angle, UnitTypeId.Degrees)));
    }

    private SiteLocationInfo ReadSite(SiteLocation site)
    {
        // SiteLocation.GeoCoordinateSystemId: since Revit 2018; latitude and longitude are deliberately not read.
        string description = site.GeoCoordinateSystemId ?? string.Empty;
        return new SiteLocationInfo(
            description.Length > 0,
            _text.Create(site.PlaceName, DataClass.Location, Aliases.Location),
            site.TimeZone,
            description.Length == 0 ? null : _text.Create(description, DataClass.Location, Aliases.Location));
    }
}
