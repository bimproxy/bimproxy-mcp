// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Core.Reports;

/// <summary>How a task ended, as the AI states it.</summary>
public enum ReportOutcome
{
    /// <summary>The task was done.</summary>
    Completed,

    /// <summary>The task could not be done.</summary>
    Failed,

    /// <summary>The task was stopped before its end.</summary>
    Cancelled,
}

/// <summary>Wire names of <see cref="ReportOutcome"/>.</summary>
public static class ReportOutcomes
{
    /// <summary>The names accepted by <c>report_task</c>.</summary>
    public static IReadOnlyList<string> Names { get; } = ["completed", "failed", "cancelled"];

    /// <summary>Parses a wire name (exact, lower case).</summary>
    public static bool TryParse(string? name, out ReportOutcome outcome)
    {
        switch (name)
        {
            case "completed":
                outcome = ReportOutcome.Completed;
                return true;
            case "failed":
                outcome = ReportOutcome.Failed;
                return true;
            case "cancelled":
                outcome = ReportOutcome.Cancelled;
                return true;
            default:
                outcome = default;
                return false;
        }
    }

    /// <summary>Gets the wire name.</summary>
    public static string NameOf(ReportOutcome outcome) => outcome switch
    {
        ReportOutcome.Completed => "completed",
        ReportOutcome.Failed => "failed",
        _ => "cancelled",
    };
}

/// <summary>Size limits of <c>report_task</c>.</summary>
public static class ReportLimits
{
    /// <summary>Longest task id.</summary>
    public const int MaxTaskIdLength = 80;

    /// <summary>Longest title.</summary>
    public const int MaxTitleLength = 120;

    /// <summary>Longest summary.</summary>
    public const int MaxSummaryLength = 120;

    /// <summary>Longest body, in UTF-8 bytes.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    /// <summary>Most element ids one link may name.</summary>
    public const int MaxIdsPerLink = 1000;
}

/// <summary>
/// A report left by the AI at the end of a task. The text is stored as received: it holds aliases, never the real
/// names, which the panel restores on screen only.
/// </summary>
/// <param name="Id">Report id (stable for a project and a task id)</param>
/// <param name="TaskId">Task id given by the AI</param>
/// <param name="ProjectKey">Project the report is about (the key of its alias table)</param>
/// <param name="Title">Title, as received</param>
/// <param name="Outcome">How the task ended</param>
/// <param name="Summary">One line, as received</param>
/// <param name="Body">Markdown subset, as received</param>
/// <param name="At">When the report was left (or last replaced)</param>
public sealed record TaskReport(
    string Id,
    string TaskId,
    string ProjectKey,
    string Title,
    ReportOutcome Outcome,
    string Summary,
    string Body,
    DateTimeOffset At);

/// <summary>A block of a parsed report body.</summary>
public abstract record ReportBlock;

/// <summary>A run of text with one format; a link names the elements it selects.</summary>
/// <param name="Text">The text</param>
/// <param name="Bold">Bold</param>
/// <param name="Italic">Italic</param>
/// <param name="Code">Inline code</param>
/// <param name="ElementIds">Elements the run links to, or null when it is not a link</param>
public sealed record ReportInline(string Text, bool Bold = false, bool Italic = false, bool Code = false, IReadOnlyList<long>? ElementIds = null);

/// <summary>A heading.</summary>
/// <param name="Level">1 to 6</param>
/// <param name="Inlines">The text</param>
public sealed record ReportHeading(int Level, IReadOnlyList<ReportInline> Inlines) : ReportBlock;

/// <summary>A paragraph.</summary>
/// <param name="Inlines">The text</param>
public sealed record ReportParagraph(IReadOnlyList<ReportInline> Inlines) : ReportBlock;

/// <summary>One item of a list, with the list nested under it, if any.</summary>
/// <param name="Inlines">The text of the item</param>
/// <param name="Children">The nested list, or null</param>
public sealed record ReportListItem(IReadOnlyList<ReportInline> Inlines, ReportList? Children);

/// <summary>A bulleted or numbered list.</summary>
/// <param name="Ordered">Numbered when true</param>
/// <param name="Items">The items</param>
public sealed record ReportList(bool Ordered, IReadOnlyList<ReportListItem> Items) : ReportBlock;

/// <summary>A pipe table; every row has as many cells as the header.</summary>
/// <param name="Header">Header cells</param>
/// <param name="Rows">Body rows</param>
public sealed record ReportTable(IReadOnlyList<IReadOnlyList<ReportInline>> Header, IReadOnlyList<IReadOnlyList<IReadOnlyList<ReportInline>>> Rows) : ReportBlock;

/// <summary>A parsed report body.</summary>
/// <param name="Blocks">The blocks, in order</param>
public sealed record ReportDocument(IReadOnlyList<ReportBlock> Blocks);
