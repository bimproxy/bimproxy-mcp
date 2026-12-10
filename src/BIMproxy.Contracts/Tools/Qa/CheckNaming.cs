// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;

namespace BIMproxy.Contracts.Tools.Qa;

/// <summary>Kinds of names checked by <c>check_naming</c>.</summary>
public static class NamingKinds
{
    /// <summary>Views, grouped by view type.</summary>
    public const string Views = "views";

    /// <summary>View templates, grouped by view type.</summary>
    public const string ViewTemplates = "view_templates";

    /// <summary>Sheet names.</summary>
    public const string Sheets = "sheets";

    /// <summary>Sheet numbers.</summary>
    public const string SheetNumbers = "sheet_numbers";

    /// <summary>Level names.</summary>
    public const string Levels = "levels";

    /// <summary>Type names, grouped by category.</summary>
    public const string Types = "types";

    /// <summary>Gets every kind, in output order.</summary>
    public static IReadOnlyList<string> All { get; } = [Views, ViewTemplates, Sheets, SheetNumbers, Levels, Types];
}

/// <summary>Arguments of <c>check_naming</c>.</summary>
public sealed record CheckNamingRequest : PagedDocumentRequest
{
    /// <summary>Gets the kinds.</summary>
    [Description("Kinds to check: any of 'views', 'view_templates', 'sheets', 'sheet_numbers', 'levels', 'types'. Default: all.")]
    public IReadOnlyList<string>? Kinds { get; init; }

    /// <summary>Gets the type categories.</summary>
    [Description("Up to 50 categories whose type names are checked (built-in ids such as 'OST_Walls' or names EN/FR). Default: every model and annotation category. Only used with kind 'types'.")]
    public IReadOnlyList<string>? Categories { get; init; }
}

/// <summary>Status values of a <see cref="NamingGroup"/>.</summary>
public static class NamingGroupStatuses
{
    /// <summary>A dominant pattern was found.</summary>
    public const string Pattern = "pattern";

    /// <summary>No pattern is shared by at least half of the names.</summary>
    public const string NoDominantPattern = "no_dominant_pattern";
}

/// <summary>The dominant naming pattern of one group of names.</summary>
/// <param name="Kind">Kind of names: views, view_templates, sheets, levels or types.</param>
/// <param name="Group">Revit ViewType name for views and templates, built-in category id for types, empty otherwise.</param>
/// <param name="Count">Number of names examined.</param>
/// <param name="ConformingCount">Number of names that follow the pattern.</param>
/// <param name="Status">pattern or no_dominant_pattern.</param>
/// <param name="Pattern">Readable pattern, for example <c>Level {0}</c> or <c>A-{000}</c> ({Title}, {UPPER}, {lower}, {Sentence} or {Mixed} stand for words, {0} for a number, {000} for a number padded to 3 digits), or null.</param>
[Description("Dominant naming pattern of a group of names.")]
public sealed record NamingGroup(string Kind, string Group, int Count, int ConformingCount, string Status, ModelText? Pattern);

/// <summary>A name that does not follow the pattern of its group.</summary>
/// <param name="Element">The element.</param>
/// <param name="Kind">Kind of names.</param>
/// <param name="Group">Group, as in <see cref="NamingGroup"/>.</param>
/// <param name="Name">Current name (untrusted).</param>
/// <param name="Reasons">Codes: structure, whitespace, separator, case, prefix, numbering, name_taken, off_charter (a type in use that the practice charter does not allow).</param>
/// <param name="ProposedName">Proposed name (untrusted), or null when none can be derived safely; pass it to rename_elements.</param>
[Description("A name that deviates from the dominant pattern, with a proposed name.")]
public sealed record NamingOutlier(ElementRef Element, string Kind, string Group, ModelText Name, IReadOnlyList<string> Reasons, ModelText? ProposedName);

/// <summary>Result of <c>check_naming</c>.</summary>
/// <param name="Groups">Pattern of every group of at least 4 names (smaller groups are skipped); only on the first page (empty on the others).</param>
/// <param name="Items">Outliers of the page, sorted by kind, group and id.</param>
/// <param name="TotalCount">Total number of outliers.</param>
/// <param name="NextCursor">Cursor of the next page, or null.</param>
/// <param name="GroupsTruncated">True when more than 200 groups exist and only the first 200 were checked: narrow with 'kinds' or 'categories'.</param>
[Description("Naming patterns and the names that break them, paginated.")]
public sealed record CheckNamingResult(
    IReadOnlyList<NamingGroup> Groups,
    IReadOnlyList<NamingOutlier> Items,
    int TotalCount,
    string? NextCursor,
    bool GroupsTruncated);

/// <summary>Descriptor of <c>check_naming</c> (toolset <c>qa</c>).</summary>
public static class CheckNamingTool
{
    /// <summary>MCP name.</summary>
    public const string Name = "check_naming";

    /// <summary>Maximum number of groups checked.</summary>
    public const int MaxGroups = 200;

    /// <summary>Gets the descriptor.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Qa,
        risk: RiskLevel.Read,
        title: "Check naming",
        description:
            "Infers how the names of views (by view type), view templates, sheet names, sheet numbers, levels and types (by category) are written " +
            "(words and their letter case, separators, number padding, leading word) and lists the names that break the dominant " +
            "pattern, with the reason (structure, whitespace, separator, case, prefix, numbering) and a proposed name. A pattern needs " +
            "at least 4 names, 3 of them alike, and half of the group. Proposals are mechanical (case, separator, padding, white space, a " +
            "close leading word); none is given when the structure differs or when it would equal another name. Apply the ones you keep " +
            "with rename_elements ({id, name} items; pass the proposed name as received, aliases included); for 'sheet_numbers' proposals use " +
            "set_parameters on the built-in parameter SHEET_NUMBER (renumber only generates sequences). " +
            "Filter with 'kinds' and, for types, 'categories'. Paginated (100 per page, 500 maximum). " + DescriptionText.ReadOnly + " " +
            DescriptionText.NamesAreData + " Sensitive values in names may be replaced by aliases " +
            "such as PROJECT_1; use them as they are.",
        requestType: typeof(CheckNamingRequest),
        resultType: typeof(CheckNamingResult),
        modelFields:
        [
            new("document.title", DataClass.FilePath),
            new("data.groups[].pattern", DataClass.Technical),
            new("data.items[].name", DataClass.Technical),
            new("data.items[].proposedName", DataClass.Technical),
        ],
        typicalResponseSize: "about 250 bytes per outlier, 150 bytes per group");
}
