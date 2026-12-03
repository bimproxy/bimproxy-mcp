// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;
using ContractParameterValue = BIMproxy.Contracts.Model.ParameterValue;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// <c>get_parameters</c>: reads parameters of one Revit element (and optionally its type) as typed values
/// with explicit units, language-independent parameter resolution, and pagination.
/// </summary>
public sealed class GetParametersHandler : RevitToolHandler<GetParametersRequest, Page<ContractParameterValue>>
{
    private readonly Paginator _paginator;
    private readonly ElementParameterResolver _resolver;
    private readonly ParameterReader _reader;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="resolver">Element parameter resolver.</param>
    /// <param name="reader">Typed parameter value reader.</param>
    public GetParametersHandler(
        ToolHandlerServices services,
        Paginator paginator,
        ElementParameterResolver resolver,
        ParameterReader reader)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => GetParametersTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetParametersRequest> RequestTypeInfo => ContractsJsonContext.Default.GetParametersRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<ContractParameterValue>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageParameterValue;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<ContractParameterValue> Execute(ToolCall<GetParametersRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document doc = toolCall.Document.Document;
        long requestedId = toolCall.Request.Id;

        Element? element = requestedId > 0 ? doc.GetElement(new ElementId(requestedId)) : null;
        if (element is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "No element with the supplied id exists in the target document.",
                "Verify the element id with 'get_element' or a list tool and retry.",
                ErrorDetails.Technical(("id", requestedId.ToString(CultureInfo.InvariantCulture))));
        }

        ElementType? elementType = null;
        if (toolCall.Request.IncludeType)
        {
            ElementId typeId = element.GetTypeId();
            if (typeId is not null && typeId != ElementId.InvalidElementId)
            {
                elementType = doc.GetElement(typeId) as ElementType;
            }
        }

        List<ParameterSlot> slots = toolCall.Request.Parameters is { } requestedParameters
            ? _resolver.ResolveRequested(element, elementType, requestedParameters)
            : ElementParameterResolver.CollectAll(element, elementType);

        return Paginator.Paginate(slots, window, slot =>
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            return _reader.Read(doc, slot.Parameter, slot.IsInstance);
        });
    }
}
