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
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mass;

/// <summary>Handler for <c>renumber</c> (core, Write): sheet numbers, room numbers or marks in a given order.</summary>
public sealed class RenumberHandler : RevitWriteHandler<RenumberRequest, RenumberResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public RenumberHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MassOperationTools.Renumber;

    /// <inheritdoc />
    protected override JsonTypeInfo<RenumberRequest> RequestTypeInfo => ContractsJsonContext.Default.RenumberRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<RenumberResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultRenumberResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<RenumberRequest> context)
    {
        List<Target> targets = Resolve(context.Document.Document, context.Request);
        int changed = targets.Count(t => !string.Equals(t.Parameter.AsString(), t.Value, StringComparison.Ordinal));
        return new WritePlan(
            CreateCount: 0,
            ModifyCount: changed,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Renumber {0} element(s).", changed));
    }

    /// <inheritdoc />
    protected override RenumberResult Apply(WriteContext<RenumberRequest> context)
    {
        Document document = context.Document.Document;
        List<Target> targets = Resolve(document, context.Request);
        var previous = targets.ToDictionary(t => t.Element.Id, t => t.Parameter.AsString() ?? string.Empty);
        List<Target> changing = targets.Where(t => !string.Equals(previous[t.Element.Id], t.Value, StringComparison.Ordinal)).ToList();
        string builtIn = targets[0].BuiltIn.ToString();

        if (changing.Count > 0)
        {
            context.Transaction("BIMproxy: renumber", () =>
            {
                foreach (Target target in changing)
                {
                    context.RecordUndoParameter(target.Element, target.Parameter, target.BuiltIn.ToString(), isTypeParameter: false);
                }

                // Numbers must stay unique while values are swapped inside the list: go through temporary values first.
                foreach (Target target in changing)
                {
                    Set(target, "bimproxy-tmp-" + RevitElements.ToInt64(target.Element.Id).ToString(CultureInfo.InvariantCulture));
                }

                foreach (Target target in changing)
                {
                    Set(target, target.Value);
                }
            });

            foreach (Target target in changing)
            {
                context.RecordModified(target.Element);
                context.RecordChange(
                    target.Element.Id,
                    target.BuiltIn.ToString(),
                    before: ParameterData.FromText(_text.Create(previous[target.Element.Id], DataClass.FreeText)),
                    after: ParameterData.FromText(_text.Create(target.Value, DataClass.FreeText)));
            }
        }

        return new RenumberResult(
            builtIn,
            changing.Count,
            targets.Select(t => new RenumberedElement(
                RevitElements.ToRef(t.Element),
                _text.Create(previous[t.Element.Id], DataClass.Technical),
                _text.Create(t.Value, DataClass.Technical))).ToList());
    }

    private static List<Target> Resolve(Document document, RenumberRequest request)
    {
        if (request.Ids is null || request.Ids.Count == 0 || request.Ids.Count > MassOperationTools.MaxElements)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'ids' must list 1 to {0} elements.", MassOperationTools.MaxElements),
                "Pass the ids in numbering order; split large lists into several calls.");
        }

        int start = request.Start ?? 1;
        int step = request.Step ?? 1;
        int digits = request.Digits ?? 0;
        if (step < 1 || step > 1000 || digits < 0 || digits > 6 || start < 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'start' must be 0 or more, 'step' 1 to 1000 and 'digits' 0 to 6.",
                "For example {\"start\": 101, \"step\": 1, \"digits\": 0, \"prefix\": \"A-\"}.");
        }

        bool number = request.Target switch
        {
            "number" => true,
            "mark" => false,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "'target' must be 'number' or 'mark'.", "Use 'number' for sheets and rooms, 'mark' for other elements."),
        };

        var targets = new List<Target>(request.Ids.Count);
        var seen = new HashSet<long>();
        for (int i = 0; i < request.Ids.Count; i++)
        {
            long id = request.Ids[i];
            if (!seen.Add(id))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "An element is listed twice.", "List each element once.", ErrorDetails.Technical(("id", Format(id))));
            }

            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            BuiltInParameter builtIn = element switch
            {
                ViewSheet when number => BuiltInParameter.SHEET_NUMBER,
                SpatialElement when number => BuiltInParameter.ROOM_NUMBER,
                not null when !number && element is not ElementType && element is not View => BuiltInParameter.ALL_MODEL_MARK,
                _ => BuiltInParameter.INVALID,
            };
            Parameter? parameter = builtIn == BuiltInParameter.INVALID ? null : element!.get_Parameter(builtIn);
            if (parameter is null || parameter.IsReadOnly || parameter.StorageType != StorageType.String)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    number ? "'number' renumbers sheets and rooms only." : "This element has no editable Mark.",
                    number ? "Use target 'mark' for doors, windows and other elements." : "Use target 'number' for sheets and rooms.",
                    ErrorDetails.Technical(("id", Format(id))));
            }

            if (targets.Count > 0 && targets[0].BuiltIn != builtIn)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "All listed elements must be of the same kind (all sheets or all rooms).", "Renumber sheets and rooms in separate calls.");
            }

            string value = (request.Prefix ?? string.Empty)
                + (start + (i * step)).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0')
                + (request.Suffix ?? string.Empty);
            targets.Add(new Target(element!, parameter, builtIn, value));
        }

        if (targets[0].BuiltIn == BuiltInParameter.SHEET_NUMBER)
        {
            var listed = new HashSet<long>(request.Ids);
            using var collector = new FilteredElementCollector(document);
            var others = new HashSet<string>(
                collector.OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                    .Where(s => !listed.Contains(RevitElements.ToInt64(s.Id)))
                    .Select(s => s.SheetNumber),
                StringComparer.OrdinalIgnoreCase);
            Target? clash = targets.FirstOrDefault(t => others.Contains(t.Value));
            if (clash is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A new sheet number is already used by a sheet outside the list.",
                    "Add that sheet to the list or choose another start or prefix.",
                    ErrorDetails.Technical(("number", clash.Value)));
            }
        }

        return targets;
    }

    private static void Set(Target target, string value)
    {
        try
        {
            ParameterWrites.SetParameterOrThrow(target.Parameter, value, "the number");
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused a number (already used, or not allowed).",
                "Choose another start, prefix or suffix.",
                ex);
        }
    }

    private static string Format(long id) => id.ToString(CultureInfo.InvariantCulture);

    private sealed record Target(Element Element, Parameter Parameter, BuiltInParameter BuiltIn, string Value);
}
