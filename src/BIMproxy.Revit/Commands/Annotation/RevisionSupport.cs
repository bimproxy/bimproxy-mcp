// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Revision values and the undo of their changes (<see cref="UndoOperationKind.RestoreRevisions"/>)</summary>
internal static class RevisionSupport
{
    /// <summary>Key of the revision description.</summary>
    public const string DescriptionKey = "description";

    /// <summary>Key of the revision date.</summary>
    public const string DateKey = "date";

    /// <summary>Key of the person who issues the revision.</summary>
    public const string IssuedByKey = "issuedBy";

    /// <summary>Key of the person the revision is issued to.</summary>
    public const string IssuedToKey = "issuedTo";

    /// <summary>Key of the issued flag.</summary>
    public const string IssuedKey = "issued";

    /// <summary>Key of the numbering sequence of a revision.</summary>
    public const string SequenceKey = "sequence";

    /// <summary>Key of the visibility of a revision.</summary>
    public const string VisibilityKey = "visibility";

    /// <summary>Key of the revisions a sheet lists by itself.</summary>
    public const string SheetKey = "sheet";

    /// <summary>Builds the undo operation that restores the current value of a revision field.</summary>
    public static UndoOperation CaptureField(Revision revision, string key)
    {
        long id = RevitElements.ToInt64(revision.Id);
        return key switch
        {
            IssuedKey => new UndoOperation(id, revision.UniqueId, UndoOperationKind.RestoreRevisions, key, ValueKind: UndoValueKind.WholeNumber, IntValue: revision.Issued ? 1 : 0),
            SequenceKey => new UndoOperation(id, revision.UniqueId, UndoOperationKind.RestoreRevisions, key, ValueKind: UndoValueKind.ElementId, ElementIdValue: RevitElements.ToInt64(revision.RevisionNumberingSequenceId)),
            VisibilityKey => new UndoOperation(id, revision.UniqueId, UndoOperationKind.RestoreRevisions, key, ValueKind: UndoValueKind.WholeNumber, IntValue: (int)revision.Visibility),
            _ => new UndoOperation(id, revision.UniqueId, UndoOperationKind.RestoreRevisions, key, ValueKind: UndoValueKind.Text, StringValue: ReadField(revision, key)),
        };
    }

    /// <summary>Builds the undo operation that restores the revisions a sheet lists by itself.</summary>
    public static UndoOperation CaptureSheet(ViewSheet sheet)
    {
        string ids = string.Join(",", sheet.GetAdditionalRevisionIds().Select(i => RevitElements.ToInt64(i).ToString(CultureInfo.InvariantCulture)));
        return new UndoOperation(RevitElements.ToInt64(sheet.Id), sheet.UniqueId, UndoOperationKind.RestoreRevisions, SheetKey, ValueKind: UndoValueKind.Text, StringValue: ids);
    }

    /// <summary>Applies one recorded revision undo operation.</summary>
    public static void Undo(Element element, UndoOperation op)
    {
        if (element is ViewSheet sheet && op.ParameterKey == SheetKey)
        {
            var ids = new List<ElementId>();
            foreach (string part in (op.StringValue ?? string.Empty).Split([','], System.StringSplitOptions.RemoveEmptyEntries))
            {
                if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
                {
                    ids.Add(new ElementId(value));
                }
            }

            sheet.SetAdditionalRevisionIds(ids);
            return;
        }

        if (element is not Revision revision || op.ParameterKey is null)
        {
            return;
        }

        if (op.ParameterKey == IssuedKey)
        {
            revision.Issued = op.IntValue == 1;
            return;
        }

        // The fields of an issued revision are locked: unlock it while the old value goes back.
        bool wasIssued = revision.Issued;
        if (wasIssued)
        {
            revision.Issued = false;
        }

        if (op.ParameterKey == SequenceKey && op.ElementIdValue is { } sequence)
        {
            revision.RevisionNumberingSequenceId = new ElementId(sequence);
        }
        else if (op.ParameterKey == VisibilityKey && op.IntValue is { } visibility)
        {
            revision.Visibility = (RevisionVisibility)visibility;
        }
        else
        {
            WriteField(revision, op.ParameterKey, op.StringValue ?? string.Empty);
        }

        if (wasIssued)
        {
            revision.Issued = true;
        }
    }

    /// <summary>Reads a text field of a revision.</summary>
    public static string ReadField(Revision revision, string key) => key switch
    {
        DescriptionKey => revision.Description ?? string.Empty,
        DateKey => revision.RevisionDate ?? string.Empty,
        IssuedByKey => revision.IssuedBy ?? string.Empty,
        IssuedToKey => revision.IssuedTo ?? string.Empty,
        _ => string.Empty,
    };

    /// <summary>Writes a text field of a revision (it must not be issued).</summary>
    public static void WriteField(Revision revision, string key, string value)
    {
        switch (key)
        {
            case DescriptionKey:
                revision.Description = value;
                break;
            case DateKey:
                revision.RevisionDate = value;
                break;
            case IssuedByKey:
                revision.IssuedBy = value;
                break;
            case IssuedToKey:
                revision.IssuedTo = value;
                break;
        }
    }
}
