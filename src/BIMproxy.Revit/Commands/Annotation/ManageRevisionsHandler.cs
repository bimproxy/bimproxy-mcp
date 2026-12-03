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
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>manage_revisions</c> (annotation, Write): create, modify, assign and unassign revisions.</summary>
public sealed class ManageRevisionsHandler : RevitWriteHandler<ManageRevisionsRequest, ManageRevisionsResult>
{
    private const string Create = "create";
    private const string Modify = "modify";
    private const string Assign = "assign";
    private const string Unassign = "unassign";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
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
        int create = validated.Operation == Create ? 1 : 0;
        int modify = validated.Operation == Create ? 0 : validated.Operation == Modify ? 1 : validated.Sheets.Count;
        return new WritePlan(
            CreateCount: create,
            ModifyCount: modify,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: validated.Operation switch
            {
                Create => "Create a revision.",
                Modify => "Modify a revision.",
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
                // Revision.Create: since Revit 2015.
                Revision revision = Revision.Create(document);
                WriteFields(revision, request);
                return revision;
            });
            context.RecordCreated(created);
            return new ManageRevisionsResult(Create, RevitElements.ToRef(created), []);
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
                // ViewSheet.GetAdditionalRevisionIds / SetAdditionalRevisionIds: since Revit 2015.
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

    private static bool HasTextFields(ManageRevisionsRequest request) =>
        request.Description is not null || request.Date is not null || request.IssuedBy is not null || request.IssuedTo is not null;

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

        if (request.Issued is true && !revision.Issued)
        {
            context.RecordUndoOperation(RevisionSupport.CaptureField(revision, RevisionSupport.IssuedKey));
            revision.Issued = true;
        }
    }

    private static Validated Validate(Document document, ManageRevisionsRequest request)
    {
        string operation = request.Operation;
        if (operation is not (Create or Modify or Assign or Unassign))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'operation' is not supported.",
                "Use create, modify, assign or unassign.");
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

        Revision revision = ResolveRevision(document, request.RevisionId);
        if (operation == Modify)
        {
            if (!HasTextFields(request) && request.Issued is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'modify' needs at least one field to change.",
                    "Pass description, date, issuedBy, issuedTo or issued.");
            }

            if (revision.Issued && HasTextFields(request) && request.Issued is not false)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This revision is issued and locked.",
                    "Pass issued: false in the same call to unlock it, then edit its fields.");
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
