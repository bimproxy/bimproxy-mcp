// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>list_keynotes</c> (annotation, Read): the entries of the keynote table.</summary>
public sealed class ListKeynotesHandler : RevitToolHandler<ListKeynotesRequest, Page<KeynoteInfo>>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListKeynotesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RevisionTools.ListKeynotes;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListKeynotesRequest> RequestTypeInfo => ContractsJsonContext.Default.ListKeynotesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<KeynoteInfo>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageKeynoteInfo;

    /// <inheritdoc />
    protected override Page<KeynoteInfo> Execute(ToolCall<ListKeynotesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        string? prefix = string.IsNullOrWhiteSpace(toolCall.Request.KeyPrefix) ? null : toolCall.Request.KeyPrefix;

        // KeynoteTable.GetKeynoteTable, KeyBasedTreeEntryTable.GetKeyBasedTreeEntries: since Revit 2015.
        KeynoteTable table = KeynoteTable.GetKeynoteTable(toolCall.Document.Document);
        var entries = new List<(string Key, string Text, string Parent)>();
        foreach (KeyBasedTreeEntry entry in table.GetKeyBasedTreeEntries())
        {
            if (prefix is not null && !entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entries.Add((entry.Key, (entry as KeynoteEntry)?.KeynoteText ?? string.Empty, entry.ParentKey ?? string.Empty));
        }

        List<(string Key, string Text, string Parent)> sorted = entries.OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        return Paginator.Paginate(sorted, window, e => new KeynoteInfo(
            _text.Create(e.Key, DataClass.Technical),
            _text.Create(e.Text, DataClass.FreeText),
            _text.Create(e.Parent, DataClass.Technical)));
    }
}
