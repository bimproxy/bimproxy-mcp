// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Sheets;

/// <summary>Handler for <c>create_sheet</c> (sheets, Write): creates a sheet with a title block.</summary>
public sealed class CreateSheetHandler : RevitWriteHandler<CreateSheetRequest, CreateSheetResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateSheetHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SheetWriteTools.CreateSheet;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateSheetRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateSheetRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateSheetResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateSheetResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateSheetRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: validated.TitleBlockTypeId == ElementId.InvalidElementId ? 1 : 2,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: "Create a sheet" + (validated.TitleBlockTypeId == ElementId.InvalidElementId ? " without title block." : " with a title block."));
    }

    /// <inheritdoc />
    protected override CreateSheetResult Apply(WriteContext<CreateSheetRequest> context)
    {
        Document document = context.Document.Document;
        Validated validated = Validate(document, context.Request);

        ViewSheet sheet = context.Transaction("BIMproxy: create sheet", () =>
        {
            // ViewSheet.Create: since Revit 2013.
            ViewSheet created = ViewSheet.Create(document, validated.TitleBlockTypeId);
            if (validated.Number is not null)
            {
                created.SheetNumber = validated.Number;
            }

            created.Name = validated.Name;
            return created;
        });

        context.RecordCreated(sheet);
        FamilyInstance? titleBlock = SheetWriteHelpers.FindTitleBlock(document, sheet);
        if (titleBlock is not null)
        {
            context.RecordCreated(titleBlock);
        }

        context.RecordChange(sheet.Id, "number", before: null, after: ParameterData.FromText(_text.Create(sheet.SheetNumber, DataClass.FreeText)));
        context.RecordChange(sheet.Id, "name", before: null, after: ParameterData.FromText(_text.Create(sheet.Name, DataClass.FreeText)));

        return new CreateSheetResult(
            SheetWriteHelpers.ToSheetInfo(sheet, _text),
            titleBlock is null ? null : RevitElements.ToRef(titleBlock),
            SheetWriteHelpers.OutlineSize(sheet));
    }

    private static Validated Validate(Document document, CreateSheetRequest request)
    {
        string name = ViewWriteHelpers.ValidateViewName(request.Name);
        string? number = null;
        if (request.Number is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Number) || !NamingUtils.IsValidName(request.Number))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'number' is empty or contains characters prohibited by Revit.",
                    "Pass a sheet number such as 'A-102' without prohibited characters (backslash : { } [ ] | ; < > ? ` ~), or omit it.");
            }

            number = request.Number.Trim();
            SheetWriteHelpers.EnsureUniqueSheetNumber(document, number);
        }

        if (request.NoTitleBlock)
        {
            if (request.TitleBlockTypeId is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'titleBlockTypeId' and 'noTitleBlock' cannot be used together.",
                    "Pass one of them, not both.");
            }

            return new Validated(number, name, ElementId.InvalidElementId);
        }

        if (request.TitleBlockTypeId is { } typeId)
        {
            if (document.GetElement(new ElementId(typeId)) is not FamilySymbol symbol
                || symbol.Category is null
                || symbol.Category.BuiltInCategory != BuiltInCategory.OST_TitleBlocks)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'titleBlockTypeId' is not a title block type.",
                    "Call list_types with category 'OST_TitleBlocks' to find title block types.");
            }

            return new Validated(number, name, symbol.Id);
        }

        using var collector = new FilteredElementCollector(document);
        FamilySymbol? first = collector
            .OfCategory(BuiltInCategory.OST_TitleBlocks)
            .WhereElementIsElementType()
            .OfType<FamilySymbol>()
            .OrderBy(s => RevitElements.ToInt64(s.Id))
            .FirstOrDefault();
        if (first is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model has no title block type.",
                "Load a title block family in Revit, or pass noTitleBlock: true.");
        }

        return new Validated(number, name, first.Id);
    }

    private sealed record Validated(string? Number, string Name, ElementId TitleBlockTypeId);
}
