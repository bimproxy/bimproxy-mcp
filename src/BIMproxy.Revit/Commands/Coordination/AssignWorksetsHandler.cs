// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Content;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Coordination;

/// <summary>
/// <c>assign_worksets</c> (coordination, Write): moves elements to a user workset through <c>ELEM_PARTITION_PARAM</c>.
/// Refused when the document is not workshared, the workset is closed or not editable, or an element is owned by another user
/// or cannot have a workset. Undone through the parameter undo.
/// </summary>
public sealed class AssignWorksetsHandler : RevitWriteHandler<AssignWorksetsRequest, AssignWorksetsResult>
{
    private const int MaxReportedIds = 10;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public AssignWorksetsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CoordinationTools.AssignWorksets;

    /// <inheritdoc />
    protected override JsonTypeInfo<AssignWorksetsRequest> RequestTypeInfo => ContractsJsonContext.Default.AssignWorksetsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<AssignWorksetsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultAssignWorksetsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<AssignWorksetsRequest> context)
    {
        Prepared prepared = Prepare(context);
        return new WritePlan(
            0,
            prepared.ToChange.Count,
            0,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Move {0} element(s) to a workset.", prepared.ToChange.Count));
    }

    /// <inheritdoc />
    protected override AssignWorksetsResult Apply(WriteContext<AssignWorksetsRequest> context)
    {
        Prepared prepared = Prepare(context);
        int worksetId = prepared.Workset.Id.IntegerValue;
        if (prepared.ToChange.Count > 0)
        {
            context.Transaction("BIMproxy: assign worksets", () =>
            {
                foreach (Element element in prepared.ToChange)
                {
                    Parameter parameter = element.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM)!;
                    int before = parameter.AsInteger();
                    context.RecordUndoParameter(element, parameter, nameof(BuiltInParameter.ELEM_PARTITION_PARAM), isTypeParameter: false);
                    if (!parameter.Set(worksetId))
                    {
                        throw new BimproxyException(
                            ErrorCodes.RevitFailure,
                            "Revit refused to move an element to this workset.",
                            "Element " + IdText(element) + " may be owned by another user: reload latest and retry.");
                    }

                    context.RecordModified(element);
                    context.RecordChange(element.Id, "workset", ParameterData.FromInteger(before), ParameterData.FromInteger(worksetId));
                }
            });
        }

        return new AssignWorksetsResult(
            worksetId,
            _text.Create(prepared.Workset.Name, DataClass.Technical),
            prepared.ToChange.Count,
            prepared.Unchanged);
    }

    private static string IdText(Element element) => RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture);

    private static BimproxyException Refused(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    private static string FirstIds(IEnumerable<Element> elements) =>
        string.Join(", ", elements.Take(MaxReportedIds).Select(IdText));

    private static Prepared Prepare(WriteContext<AssignWorksetsRequest> context)
    {
        Document document = context.Document.Document;
        IReadOnlyList<long> ids = CoordinationRules.CheckAssignWorksets(context.Request);
        if (!document.IsWorkshared)
        {
            throw Refused("The model is not workshared.", "Enable worksharing in Revit first: there are no worksets to assign.");
        }

        Workset workset;
        using (var collector = new FilteredWorksetCollector(document))
        {
            workset = collector.OfKind(WorksetKind.UserWorkset).ToWorksets().FirstOrDefault(w => w.Id.IntegerValue == context.Request.WorksetId)
                ?? throw Refused("This workset does not exist.", "Call list_worksets and use the 'id' of a user workset.");
        }

        if (!workset.IsOpen)
        {
            throw Refused("The workset is closed.", "Open the workset in Revit, then retry.");
        }

        if (!workset.IsEditable)
        {
            throw Refused("The workset is not editable by the current user.", "Another user owns it: ask them to relinquish it, or choose another workset.");
        }

        var missing = new List<long>();
        var notSupported = new List<Element>();
        var owned = new List<Element>();
        var toChange = new List<Element>();
        int unchanged = 0;
        foreach (long id in ids)
        {
            Element? element = document.GetElement(new ElementId(id));
            if (element is null)
            {
                missing.Add(id);
                continue;
            }

            Parameter? parameter = element.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
            if (element is ElementType || parameter is null || parameter.IsReadOnly)
            {
                notSupported.Add(element);
                continue;
            }

            // WorksharingUtils.GetCheckoutStatus(Document, ElementId): since Revit 2012.
            if (WorksharingUtils.GetCheckoutStatus(document, element.Id) == CheckoutStatus.OwnedByOtherUser)
            {
                owned.Add(element);
                continue;
            }

            if (element.WorksetId.IntegerValue == workset.Id.IntegerValue)
            {
                unchanged++;
            }
            else
            {
                toChange.Add(element);
            }
        }

        if (missing.Count > 0)
        {
            throw Refused(
                missing.Count.ToString(CultureInfo.InvariantCulture) + " element(s) do not exist, the first ones: " + string.Join(", ", missing.Take(MaxReportedIds)) + ".",
                "Read the elements again with query_elements.");
        }

        if (notSupported.Count > 0)
        {
            throw Refused(
                "Some elements cannot have a workset (types and some system elements), the first ones: " + FirstIds(notSupported) + ".",
                "Remove them from 'ids'.");
        }

        if (owned.Count > 0)
        {
            throw Refused(
                "Some elements are owned by another user, the first ones: " + FirstIds(owned) + ".",
                "Ask the owner to relinquish them, or synchronize with central and retry.");
        }

        return new Prepared(workset, toChange, unchanged);
    }

    private sealed record Prepared(Workset Workset, List<Element> ToChange, int Unchanged);
}
