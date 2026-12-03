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

/// <summary>Handler for <c>rename_elements</c> (core, Write): renames views, sheets, levels, rooms, grids and types.</summary>
public sealed class RenameElementsHandler : RevitWriteHandler<RenameElementsRequest, RenameElementsResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public RenameElementsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MassOperationTools.RenameElements;

    /// <inheritdoc />
    protected override JsonTypeInfo<RenameElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.RenameElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<RenameElementsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultRenameElementsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<RenameElementsRequest> context)
    {
        List<Target> targets = Resolve(context.Document.Document, context.Request);
        int changed = targets.Count(t => !string.Equals(t.Element.Name, t.NewName, StringComparison.Ordinal));
        return new WritePlan(
            CreateCount: 0,
            ModifyCount: changed,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Rename {0} element(s).", changed));
    }

    /// <inheritdoc />
    protected override RenameElementsResult Apply(WriteContext<RenameElementsRequest> context)
    {
        Document document = context.Document.Document;
        List<Target> targets = Resolve(document, context.Request);
        List<Target> changing = targets.Where(t => !string.Equals(t.Element.Name, t.NewName, StringComparison.Ordinal)).ToList();
        var previous = targets.ToDictionary(t => t.Element.Id, t => t.Element.Name);

        if (changing.Count > 0)
        {
            var oldNames = new HashSet<string>(changing.Select(t => t.Element.Name), StringComparer.OrdinalIgnoreCase);
            bool swap = changing.Any(t => oldNames.Contains(t.NewName));
            context.Transaction("BIMproxy: rename elements", () =>
            {
                foreach (Target target in changing)
                {
                    context.RecordUndoElementName(target.Element);
                }

                if (swap)
                {
                    foreach (Target target in changing)
                    {
                        SetName(target.Element, "bimproxy-tmp-" + RevitElements.ToInt64(target.Element.Id).ToString(CultureInfo.InvariantCulture));
                    }
                }

                foreach (Target target in changing)
                {
                    SetName(target.Element, target.NewName);
                }
            });

            foreach (Target target in changing)
            {
                context.RecordModified(target.Element);
                context.RecordChange(
                    target.Element.Id,
                    "name",
                    before: ParameterData.FromText(_text.Create(previous[target.Element.Id], DataClass.FreeText)),
                    after: ParameterData.FromText(_text.Create(target.Element.Name, DataClass.FreeText)));
            }
        }

        return new RenameElementsResult(
            changing.Count,
            targets.Select(t => new RenamedElement(
                RevitElements.ToRef(t.Element),
                _text.Create(previous[t.Element.Id], DataClass.Technical),
                _text.Create(t.Element.Name, DataClass.Technical))).ToList());
    }

    private static List<Target> Resolve(Document document, RenameElementsRequest request)
    {
        bool byItems = request.Items is { Count: > 0 };
        bool byRule = request.Ids is { Count: > 0 };
        if (byItems == byRule)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass either 'items' or 'ids', not both and not neither.",
                "Use 'items' [{id, name}] for explicit names, or 'ids' with find/replace, prefix or suffix.");
        }

        if (byRule && request.Find is null && request.Prefix is null && request.Suffix is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "With 'ids', give 'find' (and 'replace'), 'prefix' or 'suffix'.",
                "For example {\"ids\": [...], \"find\": \"Level\", \"replace\": \"Niveau\"}.");
        }

        if (byRule && request.Find is { Length: 0 })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'find' must not be empty.", "Omit 'find' to only add a prefix or suffix.");
        }

        int count = byItems ? request.Items!.Count : request.Ids!.Count;
        if (count > MassOperationTools.MaxElements)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "At most {0} elements per call.", MassOperationTools.MaxElements),
                "Split the renaming into several calls.");
        }

        var targets = new List<Target>(count);
        var seen = new HashSet<long>();
        IEnumerable<(long Id, string? Name)> entries = byItems
            ? request.Items!.Select(i => (i.Id, (string?)i.Name))
            : request.Ids!.Select(id => (id, (string?)null));
        foreach ((long id, string? explicitName) in entries)
        {
            if (!seen.Add(id))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "An element is listed twice.", "List each element once.", ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            Element element = ResolveElement(document, id);
            string newName = explicitName ?? ApplyRule(element.Name, request);
            Validate(element, newName, id);
            targets.Add(new Target(element, newName));
        }

        var duplicates = targets
            .GroupBy(t => (Kind: KindOf(t.Element), Name: t.NewName.ToUpperInvariant()))
            .Where(g => g.Count() > 1 && g.Key.Kind != "room" && g.Key.Kind != "sheet")
            .Select(g => g.Key.Name)
            .FirstOrDefault();
        if (duplicates is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Two listed elements of the same kind would get the same name.",
                "Give each view, level, grid or type a unique name.");
        }

        return targets;
    }

    private static string ApplyRule(string current, RenameElementsRequest request)
    {
        string name = request.Find is { } find ? ReplaceOrdinal(current, find, request.Replace ?? string.Empty) : current;
        return (request.Prefix ?? string.Empty) + name + (request.Suffix ?? string.Empty);
    }

    // string.Replace(string, string, StringComparison) does not exist on .NET Framework 4.8 (Revit 2024).
    private static string ReplaceOrdinal(string text, string find, string replace)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        int position = 0;
        int index;
        while ((index = text.IndexOf(find, position, StringComparison.Ordinal)) >= 0)
        {
            _ = builder.Append(text, position, index - position).Append(replace);
            position = index + find.Length;
        }

        return builder.Append(text, position, text.Length - position).ToString();
    }

    private static Element ResolveElement(Document document, long id)
    {
        Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
        if (element is View or Level or Grid or ElementType or SpatialElement)
        {
            return element;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            element is null ? "An id does not correspond to an element of this document." : "This element cannot be renamed by rename_elements.",
            element is null ? "Check the ids with list_views, list_sheets, list_levels or query_elements." : "Only views, sheets, levels, rooms, grids and types are renamed here; use set_parameters for other values.",
            ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
    }

    private static void Validate(Element element, string name, long id)
    {
        bool isRoom = element is SpatialElement;
        if (string.IsNullOrWhiteSpace(name) || (!isRoom && !NamingUtils.IsValidName(name)))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A new name is empty or contains characters prohibited by Revit.",
                "Remove prohibited characters (backslash : { } [ ] | ; < > ? ` ~) and retry.",
                ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
        }
    }

    private static void SetName(Element element, string name)
    {
        try
        {
            element.Name = name;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused a new name (already used by another element of the same kind, or not allowed).",
                "Choose names not used elsewhere in the model, then retry. The element id is in 'details.id'.",
                ErrorDetails.Technical(("id", RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture))));
        }
    }

    private static string KindOf(Element element) => element switch
    {
        ViewSheet => "sheet",
        View view => "view:" + view.ViewType.ToString(),
        Level => "level",
        Grid => "grid",
        SpatialElement => "room",
        ElementType type => "type:" + (type.Category?.Id.ToString() ?? string.Empty),
        _ => "other",
    };

    private sealed record Target(Element Element, string NewName);
}
