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
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Documents;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>manage_revisions</c> (annotation, Write): create, modify.</summary>
public sealed class ManageRevisionsHandler : RevitWriteHandler<ManageRevisionsRequest, ManageRevisionsResult>
{
    private const string Create = "create";
    private const string Modify = "modify";
    private const string Assign = "assign";
    private const string Unassign = "unassign";
    private const string SetNumbering = "set_numbering";
    private const string CreateSequence = "create_sequence";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageRevisionsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RevisionTools.ManageRevisions;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageRevisionsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageRevisionsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageRevisionsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageRevisionsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageRevisionsRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        int create = validated.Operation is Create or CreateSequence ? 1 : 0;
        int modify = validated.Operation switch
        {
            Create or CreateSequence => 0,
            Modify or SetNumbering => 1,
            _ => validated.Sheets.Count,
        };
        return new WritePlan(
            CreateCount: create,
            ModifyCount: modify,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: validated.Operation switch
            {
                Create => "Create a revision.",
                Modify => "Modify a revision.",
                SetNumbering => "Change the revision numbering settings.",
                CreateSequence => "Create a revision numbering sequence.",
                Assign => string.Format(CultureInfo.InvariantCulture, "Assign a revision to {0} sheet(s).", validated.Sheets.Count),
                _ => string.Format(CultureInfo.InvariantCulture, "Remove a revision from {0} sheet(s).", validated.Sheets.Count),
            });
    }

    /// <inheritdoc />
    protected override ManageRevisionsResult Apply(WriteContext<ManageRevisionsRequest> context)
    {
        Document document = context.Document.Document;
        ManageRevisionsRequest request = context.Request;
        Validated validated = Validate(document, request);

        if (validated.Operation == Create)
        {
            Revision created = context.Transaction("BIMproxy: create revision", () =>
            {
                Revision revision = Revision.Create(document);
                WriteFields(revision, request);
                return revision;
            });
            context.RecordCreated(created);
            return new ManageRevisionsResult(Create, RevitElements.ToRef(created), []);
        }

        if (validated.Operation == SetNumbering)
        {
            return ApplyNumbering(context, document, request);
        }

        if (validated.Operation == CreateSequence)
        {
            return ApplyCreateSequence(context, document, request);
        }

        Revision target = validated.Revision!;
        if (validated.Operation == Modify)
        {
            context.Transaction("BIMproxy: modify revision", () =>
            {
                RecordAndWriteFields(context, target, request);
            });
            context.RecordModified(target);
            return new ManageRevisionsResult(Modify, RevitElements.ToRef(target), []);
        }

        bool assign = validated.Operation == Assign;
        var changed = new List<ViewSheet>();
        context.Transaction(assign ? "BIMproxy: assign revision" : "BIMproxy: unassign revision", () =>
        {
            foreach (ViewSheet sheet in validated.Sheets)
            {
                HashSet<ElementId> current = [.. sheet.GetAdditionalRevisionIds()];
                bool has = current.Contains(target.Id);
                if (has == assign)
                {
                    continue;
                }

                context.RecordUndoOperation(RevisionSupport.CaptureSheet(sheet));
                _ = assign ? current.Add(target.Id) : current.Remove(target.Id);
                sheet.SetAdditionalRevisionIds(current);
                changed.Add(sheet);
            }
        });

        foreach (ViewSheet sheet in changed)
        {
            context.RecordModified(sheet);
        }

        return new ManageRevisionsResult(validated.Operation, RevitElements.ToRef(target), changed.Select(RevitElements.ToRef).ToList());
    }

    private static RevisionVisibility? ParseVisibility(string? text) => text switch
    {
        "hidden" => RevisionVisibility.Hidden,
        "tag" => RevisionVisibility.TagVisible,
        "cloudAndTag" => RevisionVisibility.CloudAndTagVisible,
        _ => null,
    };

    private static void ValidateSequence(Document document, ManageRevisionsRequest request)
    {
        string name = request.SequenceName?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'create_sequence' needs 'sequenceName'.", "Give a name such as 'Issue letters'.");
        }

        if (RevisionNumberingSequence.GetAllRevisionNumberingSequences(document).Select(id => document.GetElement(id)).OfType<RevisionNumberingSequence>()
            .Any(s => string.Equals(s.SequenceName, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A numbering sequence already has this name.", "Pick another name, or use that sequence through 'sequenceId'.");
        }

        if (request.Characters is { } characters)
        {
            if (request.StartNumber is not null || request.MinimumDigits is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'startNumber' and 'minimumDigits' are for numeric sequences.", "Leave them out with 'characters'.");
            }

            if (characters.Any(c => string.IsNullOrEmpty(c) || c.Any(ch => ch == ',')))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'characters' must be non-empty strings without commas.", "For example A, B, C.");
            }
        }
    }

    private ManageRevisionsResult ApplyNumbering(WriteContext<ManageRevisionsRequest> context, Document document, ManageRevisionsRequest request)
    {
        if (request.Numbering is not null || request.CloudSpacingMm is not null)
        {
            ProjectInfo info = document.ProjectInformation
                ?? throw new BimproxyException(ErrorCodes.WrongDocumentKind, "The document has no project information.", "Use a project document.");
            context.EnsureEditable(info);
            RevisionSettings settings = RevisionSettings.GetRevisionSettings(document);
            string before = Describe(settings);
            context.RecordUndoOperation(DocumentSettingsSupport.CaptureRevisionNumbering(document, info));
            context.Transaction("BIMproxy: revision numbering", () =>
            {
                if (request.Numbering is { } numbering)
                {
                    settings.RevisionNumbering = numbering == "perSheet" ? RevisionNumbering.PerSheet : RevisionNumbering.PerProject;
                }

                if (request.CloudSpacingMm is { } spacing)
                {
                    settings.RevisionCloudSpacing = RevitUnits.ToFeet(spacing / 1000);
                }
            });
            context.RecordChange(
                info.Id,
                "revisionNumbering",
                ParameterData.FromText(_text.Create(before, DataClass.Technical)),
                ParameterData.FromText(_text.Create(Describe(settings), DataClass.Technical)));
            context.RecordModified(info);
        }

        return new ManageRevisionsResult(SetNumbering, null, [], ReadSettings(document, _text));
    }

    private static string Describe(RevisionSettings settings) =>
        settings.RevisionNumbering + ", cloud spacing " + Math.Round(RevitUnits.ToMetres(settings.RevisionCloudSpacing) * 1000, 2).ToString(CultureInfo.InvariantCulture) + " mm";

    private ManageRevisionsResult ApplyCreateSequence(WriteContext<ManageRevisionsRequest> context, Document document, ManageRevisionsRequest request)
    {
        string name = request.SequenceName!.Trim();
        string prefix = request.Prefix ?? string.Empty;
        string suffix = request.Suffix ?? string.Empty;
        RevisionNumberingSequence created = context.Transaction("BIMproxy: create revision numbering sequence", () =>
        {
            try
            {
                if (request.Characters is { } characters)
                {
                    return RevisionNumberingSequence.CreateAlphanumericSequence(document, name, new AlphanumericRevisionSettings([.. characters], prefix, suffix));
                }

                var numeric = new NumericRevisionSettings(request.StartNumber ?? 1, prefix, suffix);
                if (request.MinimumDigits is { } digits)
                {
                    numeric.MinimumDigits = digits;
                }

                return RevisionNumberingSequence.CreateNumericSequence(document, name, numeric);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused this numbering sequence. " + RevitMessage.Of(ex), "Check the name (no { } [ ] | ; < > ? ` ~) and the characters.", ex);
            }
        });
        context.RecordCreated(created);
        return new ManageRevisionsResult(CreateSequence, null, [], ReadSettings(document, _text), RevitElements.ToRef(created));
    }

    internal static RevisionNumberingInfo ReadSettings(Document document, ModelTextFactory text)
    {
        RevisionSettings settings = RevisionSettings.GetRevisionSettings(document);
        List<RevisionSequenceInfo> sequences = [];
        foreach (ElementId id in RevisionNumberingSequence.GetAllRevisionNumberingSequences(document))
        {
            if (document.GetElement(id) is RevisionNumberingSequence sequence)
            {
                sequences.Add(new RevisionSequenceInfo(
                    RevitElements.ToRef(sequence),
                    text.Create(sequence.SequenceName, DataClass.Technical),
                    sequence.NumberType == RevisionNumberType.Alphanumeric ? "alphanumeric" : "numeric"));
            }
        }

        return new RevisionNumberingInfo(
            settings.RevisionNumbering == RevisionNumbering.PerSheet ? "perSheet" : "perProject",
            Math.Round(RevitUnits.ToMetres(settings.RevisionCloudSpacing) * 1000, 2),
            sequences);
    }

    private static bool HasLockedFields(ManageRevisionsRequest request) =>
        request.Description is not null || request.Date is not null || request.IssuedBy is not null || request.IssuedTo is not null || request.SequenceId is not null;

    private static void WriteFields(Revision revision, ManageRevisionsRequest request)
    {
        if (request.Description is not null)
        {
            revision.Description = request.Description;
        }

        if (request.Date is not null)
        {
            revision.RevisionDate = request.Date;
        }

        if (request.IssuedBy is not null)
        {
            revision.IssuedBy = request.IssuedBy;
        }

        if (request.IssuedTo is not null)
        {
            revision.IssuedTo = request.IssuedTo;
        }

        if (request.Issued is true)
        {
            revision.Issued = true;
        }
    }

    private void RecordAndWriteFields(WriteContext<ManageRevisionsRequest> context, Revision revision, ManageRevisionsRequest request)
    {
        if (request.Issued is false && revision.Issued)
        {
            context.RecordUndoOperation(RevisionSupport.CaptureField(revision, RevisionSupport.IssuedKey));
            revision.Issued = false;
        }

        var fields = new (string Key, string? Value, DataClass Class)[]
        {
            (RevisionSupport.DescriptionKey, request.Description, DataClass.FreeText),
            (RevisionSupport.DateKey, request.Date, DataClass.FreeText),
            (RevisionSupport.IssuedByKey, request.IssuedBy, DataClass.Person),
            (RevisionSupport.IssuedToKey, request.IssuedTo, DataClass.Person),
        };
        foreach ((string key, string? value, DataClass dataClass) in fields)
        {
            if (value is null)
            {
                continue;
            }

            string before = RevisionSupport.ReadField(revision, key);
            if (string.Equals(before, value, StringComparison.Ordinal))
            {
                continue;
            }

            context.RecordUndoOperation(RevisionSupport.CaptureField(revision, key));
            RevisionSupport.WriteField(revision, key, value);
            context.RecordChange(
                revision.Id,
                key,
                ParameterData.FromText(_text.Create(before, dataClass)),
                ParameterData.FromText(_text.Create(value, dataClass)));
        }

        if (request.SequenceId is { } sequenceId && RevitElements.ToInt64(revision.RevisionNumberingSequenceId) != sequenceId)
        {
            context.RecordUndoOperation(RevisionSupport.CaptureField(revision, RevisionSupport.SequenceKey));
            revision.RevisionNumberingSequenceId = new ElementId(sequenceId);
        }

        if (ParseVisibility(request.Visibility) is { } visibility && revision.Visibility != visibility)
        {
            context.RecordUndoOperation(RevisionSupport.CaptureField(revision, RevisionSupport.VisibilityKey));
            revision.Visibility = visibility;
        }

        if (request.Issued is true && !revision.Issued)
        {
            context.RecordUndoOperation(RevisionSupport.CaptureField(revision, RevisionSupport.IssuedKey));
            revision.Issued = true;
        }
    }

    private static Validated Validate(Document document, ManageRevisionsRequest request)
    {
        string operation = request.Operation;
        if (operation is not (Create or Modify or Assign or Unassign or SetNumbering or CreateSequence))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'operation' is not supported.",
                "Use create, modify, assign, unassign, set_numbering or create_sequence.");
        }

        if (operation == Create)
        {
            if (request.RevisionId is not null || request.SheetIds is { Count: > 0 })
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'create' takes no 'revisionId' and no 'sheetIds'.",
                    "Create the revision first, then call assign with its id.");
            }

            return new Validated(operation, null, []);
        }

        if (operation == SetNumbering)
        {
            if (request.Numbering is not null && request.Numbering is not ("perProject" or "perSheet"))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'numbering'.", "Use perProject or perSheet.");
            }

            if (request.CloudSpacingMm is { } spacing && !RevisionSettings.GetRevisionSettings(document).IsAcceptableRevisionCloudSpacing(RevitUnits.ToFeet(spacing / 1000)))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit does not accept this 'cloudSpacingMm'.", "Pass a length in millimetres on paper such as 12.");
            }

            return new Validated(operation, null, []);
        }

        if (operation == CreateSequence)
        {
            ValidateSequence(document, request);
            return new Validated(operation, null, []);
        }

        Revision revision = ResolveRevision(document, request.RevisionId);
        if (operation == Modify)
        {
            if (!HasLockedFields(request) && request.Issued is null && request.Visibility is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'modify' needs at least one field to change.",
                    "Pass description, date, issuedBy, issuedTo, issued, sequenceId or visibility.");
            }

            if (revision.Issued && HasLockedFields(request) && request.Issued is not false)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This revision is issued and locked.",
                    "Pass issued: false in the same call to unlock it, then edit its fields.");
            }

            if (request.SequenceId is { } sequenceId && document.GetElement(new ElementId(sequenceId)) is not RevisionNumberingSequence)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'sequenceId' is not a revision numbering sequence.", "Use an id from a create_sequence result or list_revisions 'sequenceId'.");
            }

            if (request.Visibility is not null && ParseVisibility(request.Visibility) is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'visibility'.", "Use hidden, tag or cloudAndTag.");
            }

            return new Validated(operation, revision, []);
        }

        if (request.SheetIds is not { Count: > 0 } ids || ids.Count > RevisionTools.MaxSheets)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'sheetIds' needs 1 to 500 sheet ids.",
                "Call list_sheets and pass the ids of the sheets.");
        }

        var sheets = new List<ViewSheet>(ids.Count);
        foreach (long id in ids.Distinct())
        {
            if (id <= 0 || document.GetElement(new ElementId(id)) is not ViewSheet { IsPlaceholder: false } sheet)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'sheetIds' is not a sheet of this document (or is a placeholder sheet).",
                    "Call list_sheets to find valid sheet ids.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            sheets.Add(sheet);
        }

        return new Validated(operation, revision, sheets);
    }

    private static Revision ResolveRevision(Document document, long? revisionId)
    {
        if (revisionId is not > 0 || document.GetElement(new ElementId(revisionId.Value)) is not Revision revision)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'revisionId' does not correspond to a revision of this document.",
                "Call list_revisions to find valid revision ids.");
        }

        return revision;
    }

    private sealed record Validated(string Operation, Revision? Revision, IReadOnlyList<ViewSheet> Sheets);
}
