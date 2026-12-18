// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Schedules;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Schedules;

/// <summary>Kind of schedule created by <c>create_schedule</c>.</summary>
public enum ScheduleKind
{
    /// <summary>Elements of one category.</summary>
    Regular,

    /// <summary>Key schedule of one category.</summary>
    Key,

    /// <summary>Material takeoff of one category.</summary>
    MaterialTakeoff,

    /// <summary>Sheet list.</summary>
    SheetList,

    /// <summary>Note block of one generic annotation family.</summary>
    NoteBlock,

    /// <summary>Revision schedule of a title block family.</summary>
    Revision,
}

/// <summary>Which arguments of <c>create_schedule</c> each schedule kind takes.</summary>
public static class ScheduleKindRules
{
    /// <summary>Parses the kind and checks that the category, family and filter arguments match it.</summary>
    /// <exception cref="BimproxyException">The kind is unknown, or an argument is missing or not expected.</exception>
    public static ScheduleKind Validate(string? kind, string? category, string? family, bool hasFilters)
    {
        ScheduleKind parsed = kind switch
        {
            null or ScheduleKinds.Regular => ScheduleKind.Regular,
            ScheduleKinds.Key => ScheduleKind.Key,
            ScheduleKinds.MaterialTakeoff => ScheduleKind.MaterialTakeoff,
            ScheduleKinds.SheetList => ScheduleKind.SheetList,
            ScheduleKinds.NoteBlock => ScheduleKind.NoteBlock,
            ScheduleKinds.Revision => ScheduleKind.Revision,
            _ => throw Invalid("Unknown schedule kind.", "Use regular, key, materialTakeoff, sheetList, noteBlock or revision."),
        };

        bool hasCategory = !string.IsNullOrWhiteSpace(category);
        if (TakesCategory(parsed) && !hasCategory)
        {
            throw Invalid("This schedule kind needs a 'category'.", "Pass a category such as 'OST_Doors' or 'Walls'.");
        }

        if (!TakesCategory(parsed) && hasCategory)
        {
            throw Invalid("This schedule kind takes no 'category'.", "Remove 'category': sheet lists, note blocks and revision schedules have a fixed category.");
        }

        bool hasFamily = !string.IsNullOrWhiteSpace(family);
        if (parsed == ScheduleKind.NoteBlock && !hasFamily)
        {
            throw Invalid("A note block needs a 'family'.", "Pass the name of a generic annotation family loaded in the project.");
        }

        if (parsed != ScheduleKind.NoteBlock && hasFamily)
        {
            throw Invalid("Only a note block takes a 'family'.", "Remove 'family', or pass kind: 'noteBlock'.");
        }

        // Revit refuses filters on key and revision schedules (ScheduleDefinition.CanFilter).
        if (hasFilters && parsed is ScheduleKind.Key or ScheduleKind.Revision)
        {
            throw Invalid("Key and revision schedules cannot be filtered.", "Remove 'filters'.");
        }

        return parsed;
    }

    /// <summary>Returns whether the kind schedules the elements of a category given by the caller.</summary>
    public static bool TakesCategory(ScheduleKind kind) => kind is ScheduleKind.Regular or ScheduleKind.Key or ScheduleKind.MaterialTakeoff;

    /// <summary>Returns whether the kind lists model elements, so that the schedule phase matters.</summary>
    public static bool HasPhase(ScheduleKind kind) => kind is ScheduleKind.Regular or ScheduleKind.MaterialTakeoff;

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
