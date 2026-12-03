// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>get_connectors</c> (mep, Read): connectors of MEP elements.</summary>
public sealed class GetConnectorsHandler : RevitToolHandler<GetConnectorsRequest, GetConnectorsResult>
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public GetConnectorsHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepAnalysisTools.GetConnectors;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetConnectorsRequest> RequestTypeInfo => ContractsJsonContext.Default.GetConnectorsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetConnectorsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetConnectorsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override GetConnectorsResult Execute(ToolCall<GetConnectorsRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        if (toolCall.Request.Ids is not { Count: > 0 and <= MepAnalysisTools.MaxConnectorElements } ids)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold 1 to 50 element ids.", "Pass the MEP elements to inspect.");
        }

        Transform toProject = AnalysisSupport.InternalToProject(document);
        var elements = new List<MepElementConnectors>();
        foreach (long id in ids.Distinct())
        {
            Element element = MepSupport.RequireMep(document, id, "ids");
            elements.Add(new MepElementConnectors(
                RevitElements.ToRef(element),
                MepSupport.CategoryOf(element),
                MepSupport.ConnectorsOf(element).OrderBy(c => c.Id).Select(c => ToInfo(toProject, c)).ToList()));
        }

        return new GetConnectorsResult(elements);
    }

    private static MepConnectorInfo ToInfo(Transform toProject, Connector connector)
    {
        (string? shape, double? diameter, double? width, double? height) = MepSupport.Dimensions(connector);
        List<MepConnectedTo> connectedTo = MepSupport.Peers(connector)
            .OrderBy(p => RevitElements.ToInt64(p.Owner.Id)).ThenBy(p => p.Id)
            .Select(p => new MepConnectedTo(RevitElements.ToRef(p.Owner), p.Id))
            .ToList();
        MEPSystem? system = connector.MEPSystem;
        return new MepConnectorInfo(
            connector.Id,
            connector.ConnectorType.ToString(),
            connector.Domain.ToString(),
            shape,
            diameter,
            width,
            height,
            MepSupport.DirectionOf(connector),
            MepSupport.SystemTypeOf(connector),
            MepSupport.PositionOf(toProject, connector),
            connector.IsConnected,
            connectedTo,
            system is null ? null : RevitElements.ToRef(system));
    }
}
