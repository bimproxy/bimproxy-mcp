// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Contracts.Requests;

/// <summary>Base of every request that targets a Revit document.</summary>
public abstract record DocumentRequest
{
    /// <summary>Gets the target document; null means the active document (always reported in the response).</summary>
    [Description("Document id from 'document.documentId'; omit for the active document.")]
    public string? DocumentId { get; init; }
}

/// <summary>Base of every list request. Pagination is mandatory: lists never return everything at once.</summary>
public abstract record PagedDocumentRequest : DocumentRequest
{
    /// <summary>Gets the maximum number of items to return.</summary>
    [Description("Page size (default 100).")]
    [ValueRange(1, 500)]
    public int? Limit { get; init; }

    /// <summary>Gets the cursor of the page to return.</summary>
    [Description("'nextCursor' of the previous page.")]
    public string? Cursor { get; init; }
}

/// <summary>Base of every Write, Destructive and Script request. See docs/adr/0006-tool-contract-model.md.</summary>
public abstract record WriteRequest : DocumentRequest
{
    /// <summary>Gets the idempotency key; a repeated key returns the first result instead of executing again.</summary>
    [Description("Unique key; a retry with it never applies the change twice.")]
    public string? IdempotencyKey { get; init; }

    /// <summary>Gets the model version token the AI based its decision on.</summary>
    [Description("'modelVersion' of your last read; refused if the model changed since.")]
    public string? ModelVersion { get; init; }

    /// <summary>Gets a value indicating whether to only describe the change without applying it.</summary>
    [Description("true: report the changes, apply nothing.")]
    public bool DryRun { get; init; }

    /// <summary>Gets a value indicating whether the user explicitly confirmed this change.</summary>
    [Description("true only after the user approved this change.")]
    public bool Confirm { get; init; }

    /// <summary>Gets what a Revit warning raised by this write does: <c>keep</c> (default) or <c>rollback</c>.</summary>
    [DescribeOnly]
    [Description("keep (default): a Revit warning stays and is listed in warnings[]. rollback: it cancels the write.")]
    public string? OnWarning { get; init; }

    /// <summary>Gets the failure names that do not cancel the write when <see cref="OnWarning"/> is <c>rollback</c>.</summary>
    [DescribeOnly]
    [Description("With rollback: warnings[].failureName values to keep.")]
    [ItemCount(1, 20)]
    public IReadOnlyList<string>? AcceptWarnings { get; init; }
}
