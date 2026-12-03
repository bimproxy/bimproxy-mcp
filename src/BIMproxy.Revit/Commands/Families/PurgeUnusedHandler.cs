// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using ModelText = BIMproxy.Contracts.Model.ModelText;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>
/// <c>purge_unused</c> (families, Destructive): deletes the elements nothing uses, in up to three passes, optionally
/// limited to some ids or categories. A dry run really purges inside the call's group and rolls it back, so its counts
/// are those of the real run. Always needs confirmation; no automatic undo (Ctrl+Z in Revit).
/// </summary>
public sealed class PurgeUnusedHandler : RevitWriteHandler<PurgeUnusedRequest, PurgeUnusedResult>
{
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public PurgeUnusedHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => FamilyTools.PurgeUnused;

    /// <inheritdoc />
    protected override JsonTypeInfo<PurgeUnusedRequest> RequestTypeInfo => ContractsJsonContext.Default.PurgeUnusedRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<PurgeUnusedResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultPurgeUnusedResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<PurgeUnusedRequest> context)
    {
        Document document = context.Document.Document;
        HashSet<ElementId> categories = ResolveCategories(context.Request);
        List<Element> unused = FirstPass(document, context.Request, categories);
        bool families = unused.Any(e => e is Family);
        return new WritePlan(
            0,
            0,
            unused.Count,
            families ? DeletedElementKinds.Family : DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Purge {0} unused element(s) (more may follow in later passes).", unused.Count),
            AlwaysConfirm: true);
    }

    /// <inheritdoc />
    protected override PurgeUnusedResult Apply(WriteContext<PurgeUnusedRequest> context)
    {
        Document document = context.Document.Document;
        HashSet<ElementId> categories = ResolveCategories(context.Request);
        HashSet<long>? only = context.Request.Ids is { Count: > 0 } ids ? new HashSet<long>(ids) : null;
        var byKind = new Dictionary<string, int>(StringComparer.Ordinal);
        var names = new List<ModelText>();
        int total = 0;
        int passes = 0;

        for (int pass = 1; pass <= FamilyTools.MaxPurgePasses; pass++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            // Document.GetUnusedElements(ISet<ElementId>): since Revit 2024.
            List<Element> unused = UnusedElements.Get(document, categories)
                .Where(e => only is null || only.Contains(RevitElements.ToInt64(e.Id)))
                .ToList();
            if (unused.Count == 0)
            {
                break;
            }

            // Ids, kinds and names are read before any delete: a deleted element (or one removed with its parent) is invalid.
            var candidates = unused.Select(e => (e.Id, Kind: e.GetType().Name, e.Name)).ToList();
            int purged = 0;
            context.Transaction("BIMproxy: purge unused (pass " + pass.ToString(CultureInfo.InvariantCulture) + ")", () =>
            {
                foreach ((ElementId id, string kind, string name) in candidates)
                {
                    // An element may already be gone with an element deleted earlier in this pass.
                    if (document.GetElement(id) is null)
                    {
                        continue;
                    }

                    if (TryDelete(document, id))
                    {
                        purged++;
                        byKind[kind] = byKind.TryGetValue(kind, out int count) ? count + 1 : 1;
                        if (names.Count < FamilyTools.MaxPurgeNames)
                        {
                            names.Add(_text.Create(name, DataClass.Technical));
                        }
                    }
                }
            });

            if (purged == 0)
            {
                break;
            }

            total += purged;
            passes = pass;
            if (only is not null)
            {
                break;
            }
        }

        return new PurgeUnusedResult(
            total,
            passes,
            byKind.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => new PurgedKind(p.Key, p.Value)).ToList(),
            names);
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<PurgeUnusedRequest> context, WriteChangeSnapshot changes) =>
        context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun)
            : UndoAvailability.Unavailable(DeleteElementsHandler.DeletionsUndoReason);

    private static bool TryDelete(Document document, ElementId id)
    {
        try
        {
            return document.Delete(id).Count > 0;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Revit refuses some elements (the last of a kind, a default one): they stay, the others are purged.
            return false;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return false;
        }
    }

    private HashSet<ElementId> ResolveCategories(PurgeUnusedRequest request)
    {
        var set = new HashSet<ElementId>();
        if (request.Categories is { Count: > 0 } names)
        {
            foreach (string name in names)
            {
                _ = set.Add(new ElementId(_categories.ResolveOrThrow(name)));
            }
        }

        return set;
    }

    private static List<Element> FirstPass(Document document, PurgeUnusedRequest request, ISet<ElementId> categories)
    {
        if (request.Ids is { Count: > FamilyTools.MaxElements })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 500 'ids' per call.", "Split the purge into several calls.");
        }

        List<Element> unused = UnusedElements.Get(document, categories);
        if (request.Ids is { Count: > 0 } ids)
        {
            var wanted = new HashSet<long>(ids);
            List<Element> selected = unused.Where(e => wanted.Contains(RevitElements.ToInt64(e.Id))).ToList();
            if (selected.Count != wanted.Count)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Some of the 'ids' are not unused elements.",
                    "Run purge_unused with dryRun: true and no 'ids' to see what can be purged; only unused elements can be purged.");
            }

            return selected;
        }

        return unused;
    }

    private static class UnusedElements
    {
        public static List<Element> Get(Document document, ISet<ElementId> categories) =>
            document.GetUnusedElements(categories)
                .Select(document.GetElement)
                .Where(e => e is not null)
                .ToList()!;
    }
}
